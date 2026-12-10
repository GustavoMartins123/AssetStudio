#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Indexing;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

[Collection("ResourceReaderXorHeuristic")]
public sealed class FastSceneLoadAndPrepTests
{
    private const string Fixture60003RelativePath = "6000.3/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture70000RelativePath = "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture";

    // =========================================================================
    // 1. BundleFile serializedFilesOnly + lazyBlockDecompression fallback
    // =========================================================================

    [Fact]
    public void BundleFile_SerializedFilesOnlyWithLazy_LargeSerializedFileFallsBackToLazyBlocksWithoutTempSpill()
    {
        string tempRoot = CreateTempDirectory("bundle_lazy_large_sf");
        string isolatedTempDir = Path.Combine(tempRoot, "temp_spill");
        Directory.CreateDirectory(isolatedTempDir);
        string previousTempDir = BundleFile.TemporaryDirectory;
        try
        {
            BundleFile.TemporaryDirectory = isolatedTempDir;

            byte[] cabPayload = CreateDeterministicPayload(96 * 1024, seed: 101);
            byte[] resSPayload = CreateDeterministicPayload(128 * 1024, seed: 202);
            byte[] bundleBytes = BuildLz4UnityFsBundle(
                [
                    ("CAB-large_scene", cabPayload, 4u),
                    ("CAB-large_scene.resS", resSPayload, 0u)
                ],
                blockSize: 16 * 1024);

            string bundlePath = Path.Combine(tempRoot, "large_sf.bundle");
            File.WriteAllBytes(bundlePath, bundleBytes);

            // Force lowMemoryThresholdOverride below cabPayload.Length so TryReadSerializedNodesPartial
            // returns false and falls back to TryReadFilesLazyBlocks(reader, serializedFilesOnly: true).
            using var reader = new FileReader(bundlePath);
            using var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: 32 * 1024,
                serializedFilesOnly: true,
                lazyBlockDecompression: true);

            Assert.True(bundle.UsedLazyBlockDecompression);
            Assert.True(bundle.UsedPartialDecompression);
            Assert.Equal(0, bundle.DecompressedBlockCount);
            Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            Assert.Empty(Directory.GetFiles(isolatedTempDir));

            // Only the SerializedFile node should be exposed; .resS must be omitted.
            Assert.Single(bundle.fileList);
            Assert.Equal("CAB-large_scene", bundle.fileList[0].path);
            Assert.Equal(cabPayload, ReadAllBytes(bundle.fileList[0].stream));
            Assert.Empty(Directory.GetFiles(isolatedTempDir));
        }
        finally
        {
            BundleFile.TemporaryDirectory = previousTempDir;
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void BundleFile_SerializedFilesOnlyWithLazy_NoResSNodesFallsBackToLazyBlocksWithExactParity()
    {
        string tempRoot = CreateTempDirectory("bundle_lazy_no_ress");
        string isolatedTempDir = Path.Combine(tempRoot, "temp_spill");
        Directory.CreateDirectory(isolatedTempDir);
        string previousTempDir = BundleFile.TemporaryDirectory;
        try
        {
            BundleFile.TemporaryDirectory = isolatedTempDir;

            byte[] cabA = CreateDeterministicPayload(48 * 1024, seed: 303);
            byte[] cabB = CreateDeterministicPayload(36 * 1024, seed: 404);
            byte[] bundleBytes = BuildLz4UnityFsBundle(
                [
                    ("CAB-only_a", cabA, 4u),
                    ("CAB-only_b", cabB, 4u)
                ],
                blockSize: 16 * 1024);

            string bundlePath = Path.Combine(tempRoot, "no_ress.bundle");
            File.WriteAllBytes(bundlePath, bundleBytes);

            using var reader = new FileReader(bundlePath);
            using var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: 16 * 1024,
                serializedFilesOnly: true,
                lazyBlockDecompression: true);

            Assert.True(bundle.UsedLazyBlockDecompression);
            Assert.IsType<UnityFsBlockStream>(bundle.BlocksStream);
            Assert.Empty(Directory.GetFiles(isolatedTempDir));
            Assert.Equal(2, bundle.fileList.Length);
            Assert.Equal(cabA, ReadAllBytes(bundle.fileList[0].stream));
            Assert.Equal(cabB, ReadAllBytes(bundle.fileList[1].stream));
        }
        finally
        {
            BundleFile.TemporaryDirectory = previousTempDir;
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void EphemeralBundleReader_SerializedFilesOnly_DefaultsToLazyFallbackAndRespectsExplicitOptOut()
    {
        string tempRoot = CreateTempDirectory("ephemeral_lazy_fallback");
        string isolatedTempDir = Path.Combine(tempRoot, "temp_spill");
        Directory.CreateDirectory(isolatedTempDir);
        string previousTempDir = BundleFile.TemporaryDirectory;
        try
        {
            BundleFile.TemporaryDirectory = isolatedTempDir;

            byte[] sfBytes = SyntheticSerializedFile.BuildTextAssets(
                [(PathId: 101L, Name: "LargeNote", Script: new string('A', 40 * 1024))],
                out _);
            byte[] bundleBytes = BuildLz4UnityFsBundle(
                [("CAB-ephemeral_lazy", sfBytes, 4u)],
                blockSize: 16 * 1024);
            string bundlePath = Path.Combine(tempRoot, "ephemeral_no_ress.bundle");
            File.WriteAllBytes(bundlePath, bundleBytes);

            // Even when caller passes lazyBlockDecompression: false alongside serializedFilesOnly: true,
            // default lazyFallbackWhenPartialSkipped: true streams lazily with zero temp spill.
            using (var scope = Scene3DEphemeralBundleReader.Open(
                bundlePath,
                serializedFilesOnly: true,
                lazyBlockDecompression: false,
                nonLazyLowMemoryThresholdBytes: 16 * 1024))
            {
                Assert.NotNull(scope);
                Assert.True(scope!.UsedLazyBlockDecompression);
                Assert.Empty(Directory.GetFiles(isolatedTempDir));
                var textAsset = scope.MaterializeObject<TextAsset>("CAB-ephemeral_lazy", 101L);
                Assert.NotNull(textAsset);
                Assert.Equal("LargeNote", textAsset!.m_Name);
                Assert.Equal(40 * 1024, textAsset.m_Script.Length);
            }

            // Explicit opt-out preserves non-lazy fallback behavior.
            using (var nonLazyScope = Scene3DEphemeralBundleReader.Open(
                bundlePath,
                serializedFilesOnly: true,
                lazyBlockDecompression: false,
                nonLazyLowMemoryThresholdBytes: 16 * 1024,
                lazyFallbackWhenPartialSkipped: false))
            {
                Assert.NotNull(nonLazyScope);
                Assert.False(nonLazyScope!.UsedLazyBlockDecompression);
                var textAsset = nonLazyScope.MaterializeObject<TextAsset>("CAB-ephemeral_lazy", 101L);
                Assert.NotNull(textAsset);
                Assert.Equal("LargeNote", textAsset!.m_Name);
            }
        }
        finally
        {
            BundleFile.TemporaryDirectory = previousTempDir;
            TryDeleteDirectory(tempRoot);
        }
    }

    // =========================================================================
    // 2. SceneCameraReader lazy external open & already-open Pass-1 scope reuse
    // =========================================================================

    [Fact]
    public void SceneCameraReader_ReusesPreopenedScopeWithoutReopeningOrDisposingCallerScope()
    {
        string tempRoot = CreateTempDirectory("camera_scope_reuse");
        try
        {
            // Build a bundle containing two SerializedFiles:
            //   1) CAB-scene_main (with a RenderSettings placeholder / GameObject)
            //   2) CAB-scene_sibling (with a TextAsset/MonoScript sibling file in the same bundle)
            byte[] mainSf = SyntheticSerializedFile.BuildTextAssets(
                [(PathId: 1L, Name: "SceneMarker", Script: "scene")],
                out _);
            byte[] siblingSf = SyntheticSerializedFile.BuildTextAssets(
                [(PathId: 2L, Name: "SiblingMarker", Script: "sibling")],
                out _);
            byte[] bundleBytes = BuildLz4UnityFsBundle(
                [
                    ("CAB-scene_main", mainSf, 4u),
                    ("CAB-scene_sibling", siblingSf, 4u)
                ],
                blockSize: 4096);
            string bundlePath = Path.Combine(tempRoot, "scene_bundle.bundle");
            File.WriteAllBytes(bundlePath, bundleBytes);

            using var sceneScope = Scene3DEphemeralBundleReader.Open(
                bundlePath,
                serializedFilesOnly: true,
                lazyBlockDecompression: true);
            Assert.NotNull(sceneScope);
            Assert.Equal(2, sceneScope!.SerializedFiles.Count);

            int resolveCalls = 0;
            using var reader = new SceneCameraReader(
                name =>
                {
                    resolveCalls++;
                    return string.Equals(name, "CAB-scene_sibling", StringComparison.OrdinalIgnoreCase)
                        ? bundlePath
                        : null;
                },
                new TypeTreeStore(),
                CancellationToken.None,
                alreadyOpenScope: sceneScope);

            var openMethod = typeof(SceneCameraReader).GetMethod("Open", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(openMethod);

            // Simulate an external SerializedFile (belonging to a DIFFERENT AssetsManager) asking for CAB-scene_sibling!
            using var separateManager = new AssetsManager { LazyLoading = true };
            byte[] externalSfBytes = SyntheticSerializedFile.BuildTextAssets(
                [(PathId: 99L, Name: "External", Script: "ext")],
                out _);
            using var extMs = new MemoryStream(externalSfBytes);
            using var extFileReader = new FileReader(Path.Combine(tempRoot, "CAB-external"), extMs);
            var externalSf = new SerializedFile(extFileReader, separateManager);

            // Case 1: path == null -> finds CAB-scene_sibling directly from alreadyOpenScope without calling resolveDiskPath!
            var resolvedByName = (SerializedFile?)openMethod!.Invoke(reader, [externalSf, "CAB-scene_sibling", null]);
            Assert.Same(sceneScope.FindSerializedFile("CAB-scene_sibling"), resolvedByName);
            Assert.Equal(0, resolveCalls);

            // Case 2: explicit path pointing to the same bundle -> reuses alreadyOpenScope without re-opening!
            var resolvedByPath = (SerializedFile?)openMethod.Invoke(reader, [externalSf, "CAB-scene_sibling", bundlePath]);
            Assert.Same(sceneScope.FindSerializedFile("CAB-scene_sibling"), resolvedByPath);

            reader.Dispose();

            // Caller-owned sceneScope must still be alive and readable after SceneCameraReader.Dispose().
            var stillReadable = sceneScope.MaterializeObject<TextAsset>("CAB-scene_sibling", 2L);
            Assert.NotNull(stillReadable);
            Assert.Equal("SiblingMarker", stillReadable!.m_Name);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void BundleFile_SerializedFilesOnlyWithLazy_CorruptNodeRangeStillThrowsInvalidDataException()
    {
        byte[] cabPayload = CreateDeterministicPayload(4096, seed: 77);
        byte[] bundleBytes = BuildLz4UnityFsBundle([("CAB-corrupt_node", cabPayload, 4u)], blockSize: 4096);

        // Patch the directory node's size field to exceed total uncompressed stream length.
        byte[] needle = Encoding.ASCII.GetBytes("CAB-corrupt_node\0");
        int namePos = bundleBytes.AsSpan().IndexOf(needle);
        Assert.True(namePos > 20);
        int sizeFieldPos = namePos - 12; // offset(8) + size(8) + flags(4) immediately precede path
        BinaryPrimitives.WriteInt64BigEndian(bundleBytes.AsSpan(sizeFieldPos, 8), cabPayload.Length + 1024L);

        using var ms = new MemoryStream(bundleBytes);
        using var reader = new FileReader("corrupt_node.bundle", ms);
        Assert.Throws<InvalidDataException>(() => new BundleFile(
            reader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: 1024,
            serializedFilesOnly: true,
            lazyBlockDecompression: true));
    }

    [Fact]
    public void SceneCameraReader_ExternalLargeBundleOpensLazilyWithoutTempSpill()
    {
        string tempRoot = CreateTempDirectory("camera_external_lazy");
        string isolatedTempDir = Path.Combine(tempRoot, "temp_spill");
        Directory.CreateDirectory(isolatedTempDir);
        string previousTempDir = BundleFile.TemporaryDirectory;
        try
        {
            BundleFile.TemporaryDirectory = isolatedTempDir;

            // External bundle with no .resS and large SerializedFile payload -> previously fell through to %TEMP%.
            byte[] extSfBytes = SyntheticSerializedFile.BuildTextAssets(
                [(PathId: 401L, Name: "ExternalScriptPayload", Script: new string('B', 32 * 1024))],
                out _);
            string extBundlePath = Path.Combine(tempRoot, "external_shared.bundle");
            File.WriteAllBytes(extBundlePath, BuildLz4UnityFsBundle([("CAB-external_shared", extSfBytes, 4u)], blockSize: 8192));

            using var ownerManager = new AssetsManager { LazyLoading = true };
            byte[] ownerSfBytes = SyntheticSerializedFile.BuildTextAssets([(PathId: 1L, Name: "Owner", Script: "o")], out _);
            using var ownerMs = new MemoryStream(ownerSfBytes);
            using var ownerFr = new FileReader(Path.Combine(tempRoot, "CAB-owner"), ownerMs);
            var ownerSf = new SerializedFile(ownerFr, ownerManager);

            using var cameraReader = new SceneCameraReader(
                name => string.Equals(name, "CAB-external_shared", StringComparison.OrdinalIgnoreCase) ? extBundlePath : null,
                new TypeTreeStore(),
                CancellationToken.None);

            var openMethod = typeof(SceneCameraReader).GetMethod("Open", BindingFlags.Instance | BindingFlags.NonPublic);
            var scopesField = typeof(SceneCameraReader).GetField("scopes", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(openMethod);
            Assert.NotNull(scopesField);

            var openedSf = (SerializedFile?)openMethod!.Invoke(cameraReader, [ownerSf, "CAB-external_shared", null]);
            Assert.NotNull(openedSf);
            Assert.Equal("CAB-external_shared", openedSf!.fileName);
            Assert.Empty(Directory.GetFiles(isolatedTempDir));

            var scopesDict = (Dictionary<string, Scene3DEphemeralBundleScope>)scopesField!.GetValue(cameraReader)!;
            Assert.Single(scopesDict);
            Assert.True(scopesDict.Values.Single().UsedLazyBlockDecompression);
        }
        finally
        {
            BundleFile.TemporaryDirectory = previousTempDir;
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void BuildDirectSplitSceneMesh_InvertedClosedSolidWinding_MatchesReferenceByteForByte()
    {
        // Build a closed unit box (12 triangles across +/-X, +/-Y, +/-Z) with intentionally inverted winding
        // relative to outward vertex normals to exercise EnsureTriangleWindingMatchesVertexNormalsSplit parity.
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "InvertedBox";
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, true);

        NumericsVector3[] corners =
        [
            new(-1, -1, -1), new(1, -1, -1), new(1, 1, -1), new(-1, 1, -1),
            new(-1, -1,  1), new(1, -1,  1), new(1, 1,  1), new(-1, 1,  1)
        ];
        mesh.m_VertexCount = 8;
        mesh.m_Vertices = new float[24];
        mesh.m_Normals = new float[24];
        mesh.m_UV0 = new float[16];
        for (int i = 0; i < 8; i++)
        {
            var c = corners[i];
            var n = NumericsVector3.Normalize(c);
            mesh.m_Vertices[i * 3 + 0] = c.X;
            mesh.m_Vertices[i * 3 + 1] = c.Y;
            mesh.m_Vertices[i * 3 + 2] = c.Z;
            mesh.m_Normals[i * 3 + 0] = n.X;
            mesh.m_Normals[i * 3 + 1] = n.Y;
            mesh.m_Normals[i * 3 + 2] = n.Z;
            mesh.m_UV0[i * 2 + 0] = c.X * 0.5f + 0.5f;
            mesh.m_UV0[i * 2 + 1] = c.Y * 0.5f + 0.5f;
        }

        // Inverted winding for all 6 faces (12 triangles).
        mesh.m_Indices =
        [
            0, 1, 2, 0, 2, 3, // -Z
            4, 6, 5, 4, 7, 6, // +Z
            0, 4, 5, 0, 5, 1, // -Y
            3, 2, 6, 3, 6, 7, // +Y
            0, 3, 7, 0, 7, 4, // -X
            1, 5, 6, 1, 6, 2  // +X
        ];
        mesh.m_SubMeshes =
        [
            new SubMesh
            {
                firstByte = 0,
                indexCount = 36,
                topology = GfxPrimitiveType.Triangles,
                baseVertex = 0,
                firstVertex = 0,
                vertexCount = 8
            }
        ];

        AssertDirectSplitMatchesReferenceBitExact(mesh, firstSubMesh: 0, subMeshCount: 1, expectExtended: false);
    }

    // =========================================================================
    // 3. BuildDirectSplitSceneMesh bit-exact parity vs BuildSceneMeshVertices + PackSplitStreams
    // =========================================================================

    [Fact]
    public void BuildDirectSplitSceneMesh_CompactMesh_MatchesReferenceByteForByte()
    {
        var mesh = CreateSyntheticUnityMesh(
            includeNormals: true,
            includeTangents: true,
            includePartialMissingTangent: false,
            includeColors: true,
            hdrColors: false,
            includeUv1: true,
            includeUv2To7: false,
            uv0Components: 2,
            includeSkinning: false,
            subMeshCount: 1,
            includeNonFiniteValues: false);

        AssertDirectSplitMatchesReferenceBitExact(mesh, firstSubMesh: 0, subMeshCount: 0, expectExtended: false);
    }

    [Fact]
    public void BuildDirectSplitSceneMesh_ExtendedMeshWithUv2To7SkinningHdrColorsAndUv0Zw_MatchesReferenceByteForByte()
    {
        var mesh = CreateSyntheticUnityMesh(
            includeNormals: true,
            includeTangents: true,
            includePartialMissingTangent: true,
            includeColors: true,
            hdrColors: true,
            includeUv1: true,
            includeUv2To7: true,
            uv0Components: 4,
            includeSkinning: true,
            subMeshCount: 1,
            includeNonFiniteValues: false);

        AssertDirectSplitMatchesReferenceBitExact(mesh, firstSubMesh: 0, subMeshCount: 0, expectExtended: true);
    }

    [Fact]
    public void BuildDirectSplitSceneMesh_MultiSubMeshCompactedMissingNormalsAndNaNs_MatchesReferenceByteForByte()
    {
        // Multi-submesh mesh without normals or tangents + NaN vertex coordinate to exercise
        // compaction, smooth normal synthesis, tangent synthesis, and sign-bit edge cases.
        var mesh = CreateSyntheticUnityMesh(
            includeNormals: false,
            includeTangents: false,
            includePartialMissingTangent: false,
            includeColors: false,
            hdrColors: false,
            includeUv1: true,
            includeUv2To7: false,
            uv0Components: 2,
            includeSkinning: false,
            subMeshCount: 4,
            includeNonFiniteValues: true);

        for (int s = 0; s < 4; s++)
        {
            AssertDirectSplitMatchesReferenceBitExact(mesh, firstSubMesh: s, subMeshCount: 1, expectExtended: false);
        }

        // Combined multi-submesh slice (non-compacted when covering >= 75% of vertices).
        AssertDirectSplitMatchesReferenceBitExact(mesh, firstSubMesh: 0, subMeshCount: 4, expectExtended: false);
    }

    [Fact]
    public void BuildDirectSplitSceneMesh_DeformedOverrideAndInterleavedFallback_MatchReferenceByteForByte()
    {
        var mesh = CreateSyntheticUnityMesh(
            includeNormals: true,
            includeTangents: false,
            includePartialMissingTangent: false,
            includeColors: true,
            hdrColors: false,
            includeUv1: true,
            includeUv2To7: false,
            uv0Components: 2,
            includeSkinning: false,
            subMeshCount: 2,
            includeNonFiniteValues: false);

        float[] overridePos = new float[mesh.m_VertexCount * 3];
        float[] overrideNrm = new float[mesh.m_VertexCount * 3];
        for (int i = 0; i < mesh.m_VertexCount; i++)
        {
            overridePos[i * 3 + 0] = mesh.m_Vertices![i * 3 + 0] * 1.25f + 0.3f;
            overridePos[i * 3 + 1] = mesh.m_Vertices[i * 3 + 1] * 0.85f - 0.1f;
            overridePos[i * 3 + 2] = mesh.m_Vertices[i * 3 + 2] + 0.5f;
            overrideNrm[i * 3 + 0] = 0f;
            overrideNrm[i * 3 + 1] = 1f;
            overrideNrm[i * 3 + 2] = 0f;
        }

        var direct = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(mesh, 1, 1, overridePos, overrideNrm);
        var refBuilt = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, 1, 1, overridePos, overrideNrm);
        AssertSplitMatchesBuiltVerticesBitExact(direct, refBuilt.Vertices, refBuilt.Indices, expectExtended: false);

        // Interleaved fallback path parity vs ConvertInterleavedToVertices + PackSplitStreams.
        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, 0, 1);
        Assert.True(payload.IsValid);
        var directInterleaved = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(
            payload.InterleavedPosNormUv,
            payload.Indices,
            payload.Uv1);
        var refInterleaved = Scene3DShaderAssetSession.ConvertInterleavedToVertices(
            payload.InterleavedPosNormUv,
            payload.Indices,
            payload.Uv1);
        AssertSplitMatchesBuiltVerticesBitExact(directInterleaved, refInterleaved.Vertices, refInterleaved.Indices, expectExtended: false);
    }

    [Theory]
    [InlineData(Fixture60003RelativePath)]
    [InlineData(Fixture70000RelativePath)]
    public void BuildDirectSplitSceneMesh_RealFixtureMeshes_MatchReferenceByteForByte(string fixtureRelativePath)
    {
        string path = UnityFixtureCorpus.File(fixtureRelativePath);
        using var scope = Scene3DEphemeralBundleReader.Open(path, serializedFilesOnly: false, lazyBlockDecompression: true);
        Assert.NotNull(scope);

        int testedMeshes = 0;
        foreach (var sf in scope!.SerializedFiles)
        {
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != (int)ClassIDType.Mesh)
                {
                    continue;
                }

                var mesh = scope.MaterializeObject<Mesh>(sf.fileName, info.m_PathID, cacheInSerializedFile: false);
                if (mesh == null)
                {
                    continue;
                }

                mesh.EnsureProcessed();
                if (mesh.m_VertexCount <= 0 || mesh.m_Indices.Count < 3)
                {
                    continue;
                }

                int subCount = Math.Max(1, mesh.m_SubMeshes?.Length ?? 0);
                for (int s = 0; s < subCount; s++)
                {
                    var refBuilt = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, s, 1);
                    var direct = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(mesh, s, 1);
                    ShaderPreviewRenderer.PackSplitStreams(refBuilt.Vertices, out _, out _, out var refStream2, out _);
                    AssertSplitMatchesBuiltVerticesBitExact(direct, refBuilt.Vertices, refBuilt.Indices, expectExtended: refStream2 != null);
                }

                testedMeshes++;
            }
        }

        Assert.True(testedMeshes > 0, $"Expected at least one Mesh in fixture '{fixtureRelativePath}'.");
    }

    // =========================================================================
    // 4. Multi-submesh deduplication, parallel batch mesh prep & TerrainData cache
    // =========================================================================

    [Fact]
    public void PrepareSplitMeshesBatch_DeduplicatesMultiSubMeshReadsAndMatchesAcrossThreads()
    {
        string tempRoot = CreateTempDirectory("parallel_mesh_dedup");
        try
        {
            // Build two serialized multi-submesh Unity Meshes inside a UnityFS bundle:
            // Mesh 1001: 4 submeshes, Mesh 1002: 3 submeshes -> 7 Scene3DUniqueMesh slices, only 2 unique Meshes.
            byte[] mesh1Payload = BuildSerializedUnityMeshPayload(
                name: "SharedStaticBatchA",
                subMeshes:
                [
                    (Center: new NumericsVector3(1f, 2f, 3f), Extent: new NumericsVector3(0.5f, 0.5f, 0.5f), TriOffset: 0, VertexOffset: 0),
                    (Center: new NumericsVector3(4f, 2f, 3f), Extent: new NumericsVector3(0.5f, 0.5f, 0.5f), TriOffset: 3, VertexOffset: 3),
                    (Center: new NumericsVector3(7f, 2f, 3f), Extent: new NumericsVector3(0.5f, 0.5f, 0.5f), TriOffset: 6, VertexOffset: 6),
                    (Center: new NumericsVector3(10f, 2f, 3f), Extent: new NumericsVector3(0.5f, 0.5f, 0.5f), TriOffset: 9, VertexOffset: 9)
                ]);
            byte[] mesh2Payload = BuildSerializedUnityMeshPayload(
                name: "SharedStaticBatchB",
                subMeshes:
                [
                    (Center: new NumericsVector3(-2f, 0f, 1f), Extent: new NumericsVector3(1f, 1f, 1f), TriOffset: 0, VertexOffset: 0),
                    (Center: new NumericsVector3(-5f, 0f, 1f), Extent: new NumericsVector3(1f, 1f, 1f), TriOffset: 3, VertexOffset: 3),
                    (Center: new NumericsVector3(-8f, 0f, 1f), Extent: new NumericsVector3(1f, 1f, 1f), TriOffset: 6, VertexOffset: 6)
                ]);

            byte[] sfBytes = BuildSerializedFileWithObjects(
                "2022.3.40f1",
                [(ClassId: (int)ClassIDType.Mesh, TypeIndex: 0)],
                [
                    (PathId: 1001L, TypeIndex: 0, Payload: mesh1Payload),
                    (PathId: 1002L, TypeIndex: 0, Payload: mesh2Payload)
                ]);

            string bundlePath = Path.Combine(tempRoot, "multi_submesh.bundle");
            File.WriteAllBytes(bundlePath, BuildLz4UnityFsBundle([("CAB-multisub", sfBytes, 4u)], blockSize: 4096));

            var uniqueMeshes = new List<Scene3DUniqueMesh>();
            int idx = 0;
            for (int s = 0; s < 4; s++)
            {
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = idx++,
                    Name = $"SharedStaticBatchA_sub{s}",
                    MeshSourceFileName = "CAB-multisub",
                    MeshOriginalPath = bundlePath,
                    MeshPathId = 1001L,
                    FirstSubMesh = s,
                    SubMeshCount = 1
                });
            }
            for (int s = 0; s < 3; s++)
            {
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = idx++,
                    Name = $"SharedStaticBatchB_sub{s}",
                    MeshSourceFileName = "CAB-multisub",
                    MeshOriginalPath = bundlePath,
                    MeshPathId = 1002L,
                    FirstSubMesh = s,
                    SubMeshCount = 1
                });
            }

            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "MultiSubMeshScene",
                UniqueMeshes = uniqueMeshes
            };

            using var mainManager = new AssetsManager { LazyLoading = true };
            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name => string.Equals(name, "CAB-multisub", StringComparison.OrdinalIgnoreCase) ? bundlePath : null);

            int[] allIndices = Enumerable.Range(0, 7).ToArray();

            // Serial batch baseline (1T)
            var serialResults = session.PrepareSplitMeshesBatch(snapshot, allIndices, CancellationToken.None, maxDegreeOfParallelism: 1);
            Assert.Equal(2, session.LastBatchUniqueMeshDecodeCount);
            Assert.Equal(7, session.LastBatchPreparedSliceCount);
            Assert.Equal(7, serialResults.Count);

            // Parallel batch (8T) across multiple iterations to confirm determinism and 0 race conditions.
            for (int iter = 0; iter < 4; iter++)
            {
                int callbackCount = 0;
                var parallelResults = session.PrepareSplitMeshesBatch(
                    snapshot,
                    allIndices,
                    CancellationToken.None,
                    maxDegreeOfParallelism: 8,
                    onMeshPrepared: (_, _) => Interlocked.Increment(ref callbackCount));

                Assert.Equal(2, session.LastBatchUniqueMeshDecodeCount);
                Assert.Equal(7, session.LastBatchPreparedSliceCount);
                Assert.Equal(7, callbackCount);
                Assert.Equal(7, parallelResults.Count);

                for (int m = 0; m < 7; m++)
                {
                    var serialSplit = serialResults[m].PrepackedSplit;
                    var parallelSplit = parallelResults[m].PrepackedSplit;
                    Assert.NotNull(serialSplit);
                    Assert.NotNull(parallelSplit);
                    AssertPrepackedSplitEqualBitExact(serialSplit!, parallelSplit!);

                    // Verify parity against single-mesh TryPrepareMesh + PackSplitStreams!
                    var refLegacy = session.TryPrepareMesh(snapshot, m, null, CancellationToken.None);
                    Assert.NotNull(refLegacy);
                    AssertSplitMatchesBuiltVerticesBitExact(parallelSplit!, refLegacy!.Vertices, refLegacy.Indices, expectExtended: false);
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void TerrainDataPassCache_CachesSingleDecodePerPassAndClearsOnDispose()
    {
        using var mainManager = new AssetsManager { LazyLoading = true };
        using var ms = new MemoryStream(SyntheticSerializedFile.BuildTextAssets([(PathId: 1L, Name: "Stub", Script: "x")], out _));
        using var fr = new FileReader("CAB-terrain_mem", ms);
        var sf = new SerializedFile(fr, mainManager);
        var terrain = (TerrainData)RuntimeHelpers.GetUninitializedObject(typeof(TerrainData));
        terrain.assetsFile = sf;
        terrain.m_PathID = 5001L;
        terrain.m_Name = "SyntheticTerrain";
        terrain.type = ClassIDType.TerrainData;
        sf.AddObject(terrain);
        mainManager.assetsFileList.Add(sf);

        using var session = new Scene3DShaderAssetSession(mainManager, _ => null);

        // Inside cache scope, multiple reads of the same TerrainData decode only once.
        using (session.BeginTerrainDataCacheScope())
        {
            var first = session.ReadTerrainData("CAB-terrain_mem", null, 5001L, CancellationToken.None);
            var second = session.ReadTerrainData("CAB-terrain_mem", null, 5001L, CancellationToken.None);
            var third = session.ReadTerrainData("CAB-terrain_mem", null, 5001L, CancellationToken.None);
            Assert.Same(terrain, first);
            Assert.Same(first, second);
            Assert.Same(first, third);
            Assert.Equal(1, session.TotalTerrainDataDecodeCount);
        }

        // After scope disposal, the cache is cleared and the next call re-reads cleanly.
        var afterScope = session.ReadTerrainData("CAB-terrain_mem", null, 5001L, CancellationToken.None);
        Assert.Same(terrain, afterScope);
        Assert.Equal(2, session.TotalTerrainDataDecodeCount);
    }

    // =========================================================================
    // 5. TryReadFastMeshHeaderBounds exact AABB parity & empty-AABB fallback
    // =========================================================================

    [Theory]
    [InlineData(Fixture60003RelativePath)]
    [InlineData(Fixture70000RelativePath)]
    public void TryReadFastMeshHeaderBounds_RealFixtures_MatchFullMeshConstructorExactly(string fixtureRelativePath)
    {
        string path = UnityFixtureCorpus.File(fixtureRelativePath);
        using var scope = Scene3DEphemeralBundleReader.Open(path, serializedFilesOnly: false, lazyBlockDecompression: true);
        Assert.NotNull(scope);

        int verified = 0;
        foreach (var sf in scope!.SerializedFiles)
        {
            using var reusableReader = sf.reader.Clone();
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != (int)ClassIDType.Mesh)
                {
                    continue;
                }

                bool headerOk = Scene3DShaderAssetSession.TryReadFastMeshHeaderBounds(
                    sf,
                    info.m_PathID,
                    out var fastBounds,
                    reusableReader,
                    allowFullMeshFallback: false);

                var fullMesh = AssetsManager.CreateObjectFromReader(new ObjectReader(reusableReader, sf, info)) as Mesh;
                Assert.NotNull(fullMesh);

                bool fullHasAnyAabb = fullMesh!.m_SubMeshes != null
                    && fullMesh.m_SubMeshes.Any(sm => sm?.localAABB != null
                        && (sm.localAABB.m_Extent.X * sm.localAABB.m_Extent.X
                            + sm.localAABB.m_Extent.Y * sm.localAABB.m_Extent.Y
                            + sm.localAABB.m_Extent.Z * sm.localAABB.m_Extent.Z) > 1e-8f);

                Assert.Equal(fullHasAnyAabb, headerOk);
                if (headerOk)
                {
                    Assert.NotNull(fastBounds);
                    Assert.Equal(fullMesh.m_Name ?? string.Empty, fastBounds!.Name);
                    Assert.Equal(fullMesh.m_SubMeshes!.Length, fastBounds.SubMeshCount);
                    for (int s = 0; s < fullMesh.m_SubMeshes.Length; s++)
                    {
                        var aabb = fullMesh.m_SubMeshes[s].localAABB!;
                        var expectedCenter = new NumericsVector3(-aabb.m_Center.X, aabb.m_Center.Y, aabb.m_Center.Z);
                        var expectedExtent = new NumericsVector3(MathF.Abs(aabb.m_Extent.X), MathF.Abs(aabb.m_Extent.Y), MathF.Abs(aabb.m_Extent.Z));
                        if (expectedExtent.LengthSquared() > 1e-8f)
                        {
                            Assert.Equal(expectedCenter - expectedExtent, fastBounds.SubMeshBounds[s].Min);
                            Assert.Equal(expectedCenter + expectedExtent, fastBounds.SubMeshBounds[s].Max);
                        }
                    }
                    verified++;
                }
            }
        }

        Assert.True(verified > 0, $"Expected at least one Mesh with valid header AABBs in '{fixtureRelativePath}'.");
    }

    [Fact]
    public void TryReadFastMeshHeaderBounds_MissingOrZeroAabb_ReturnsFalseAndFallsBackToVertexBoundsWhenAllowed()
    {
        byte[] zeroAabbMesh = BuildSerializedUnityMeshPayload(
            name: "ZeroAabbMesh",
            subMeshes:
            [
                (Center: NumericsVector3.Zero, Extent: NumericsVector3.Zero, TriOffset: 0, VertexOffset: 0)
            ]);
        byte[] partialAabbMesh = BuildSerializedUnityMeshPayload(
            name: "PartialAabbMesh",
            subMeshes:
            [
                (Center: new NumericsVector3(2f, 3f, 4f), Extent: new NumericsVector3(1f, 2f, 3f), TriOffset: 0, VertexOffset: 0),
                (Center: NumericsVector3.Zero, Extent: NumericsVector3.Zero, TriOffset: 3, VertexOffset: 3)
            ]);

        byte[] sfBytes = BuildSerializedFileWithObjects(
            "2022.3.40f1",
            [(ClassId: (int)ClassIDType.Mesh, TypeIndex: 0)],
            [
                (PathId: 2001L, TypeIndex: 0, Payload: zeroAabbMesh),
                (PathId: 2002L, TypeIndex: 0, Payload: partialAabbMesh)
            ]);

        using var manager = new AssetsManager { LazyLoading = true };
        using var ms = new MemoryStream(sfBytes);
        using var fr = new FileReader("CAB-header_bounds", ms);
        var sf = new SerializedFile(fr, manager);

        // 1. All-zero AABB returns false when fallback disabled, and computes exact vertex AABB when fallback enabled.
        Assert.False(Scene3DShaderAssetSession.TryReadFastMeshHeaderBounds(sf, 2001L, out var noFallback, allowFullMeshFallback: false));
        Assert.Null(noFallback);

        Assert.True(Scene3DShaderAssetSession.TryReadFastMeshHeaderBounds(sf, 2001L, out var withFallback, allowFullMeshFallback: true));
        Assert.NotNull(withFallback);
        Assert.Equal("ZeroAabbMesh", withFallback!.Name);
        Assert.True((withFallback.FullMax - withFallback.FullMin).LengthSquared() > 1e-4f);

        // 2. Partial AABB fills empty submesh 1 with full mesh bounds matching submesh 0.
        Assert.True(Scene3DShaderAssetSession.TryReadFastMeshHeaderBounds(sf, 2002L, out var partialBounds, allowFullMeshFallback: false));
        Assert.NotNull(partialBounds);
        Assert.Equal("PartialAabbMesh", partialBounds!.Name);
        Assert.Equal(2, partialBounds.SubMeshCount);
        var expectedMin = new NumericsVector3(-3f, 1f, 1f);
        var expectedMax = new NumericsVector3(-1f, 5f, 7f);
        Assert.Equal(expectedMin, partialBounds.FullMin);
        Assert.Equal(expectedMax, partialBounds.FullMax);
        Assert.Equal((expectedMin, expectedMax), partialBounds.SubMeshBounds[0]);
        Assert.Equal((expectedMin, expectedMax), partialBounds.SubMeshBounds[1]);
    }

    // =========================================================================
    // 6. Session RAM Trim: cacheInFile = false + DefaultMaxOpenBundles <= 10 + Byte-Aware LRU
    // =========================================================================

    [Fact]
    public void ShaderAssetSession_DoesNotCacheHeavyAssetsInEphemeralSerializedFiles()
    {
        Assert.False(Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(ClassIDType.Texture2D));
        Assert.False(Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(ClassIDType.Cubemap));
        Assert.False(Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(ClassIDType.Texture2DArray));
        Assert.False(Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(ClassIDType.Texture3D));
        Assert.False(Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(ClassIDType.Shader));
        Assert.False(Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(ClassIDType.Mesh));
        Assert.False(Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(ClassIDType.Material));

        string fixturePath = UnityFixtureCorpus.File(Fixture60003RelativePath);
        string sfName;
        long texturePathId;
        long materialPathId;
        long meshPathId;
        using (var probe = Scene3DEphemeralBundleReader.Open(fixturePath))
        {
            Assert.NotNull(probe);
            var sf = probe!.SerializedFiles.First(f =>
                f.m_Objects.Any(o => o.classID == (int)ClassIDType.Texture2D)
                && f.m_Objects.Any(o => o.classID == (int)ClassIDType.Material)
                && f.m_Objects.Any(o => o.classID == (int)ClassIDType.Mesh));
            sfName = sf.fileName;
            texturePathId = sf.m_Objects.First(o => o.classID == (int)ClassIDType.Texture2D).m_PathID;
            materialPathId = sf.m_Objects.First(o => o.classID == (int)ClassIDType.Material).m_PathID;
            meshPathId = sf.m_Objects.First(o => o.classID == (int)ClassIDType.Mesh).m_PathID;
        }

        using var mainManager = new AssetsManager { LazyLoading = true };
        using var session = new Scene3DShaderAssetSession(
            mainManager,
            name => string.Equals(name, sfName, StringComparison.OrdinalIgnoreCase) ? fixturePath : null);
        var cache = new ShaderPreviewSceneCache();

        // Load a texture, material (and its shader), and mesh ephemerally through the session.
        _ = session.TryPrepareTexture(new Scene3DAssetRef(sfName, texturePathId), linearColorSpace: false, cache, CancellationToken.None, out _);
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "CachePolicyTest",
            UniqueMeshes =
            [
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "FixtureMesh",
                    MeshSourceFileName = sfName,
                    MeshOriginalPath = fixturePath,
                    MeshPathId = meshPathId,
                    FirstSubMesh = 0,
                    SubMeshCount = 1
                }
            ]
        };
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "FixtureItem",
            SourceFileName = sfName,
            MaterialSourceFileName = sfName,
            MaterialPathId = materialPathId
        };
        _ = session.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
        _ = session.TryPrepareMesh(snapshot, 0, null, CancellationToken.None);

        // Inspect ephemeral AssetsManager's SerializedFile.Objects: zero Texture2D/Cubemap/Shader/Mesh/Material cached!
        var activeManagerField = typeof(Scene3DShaderAssetSession).GetField("_activeManager", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(activeManagerField);
        var activeManager = (AssetsManager?)activeManagerField!.GetValue(session);
        Assert.NotNull(activeManager);
        Assert.NotEmpty(activeManager!.assetsFileList);

        foreach (var sf in activeManager.assetsFileList)
        {
            foreach (var cachedObj in sf.Objects)
            {
                Assert.True(
                    Scene3DShaderAssetSession.ShouldCacheObjectInEphemeralFile(cachedObj.type),
                    $"Unexpected heavy asset {cachedObj.type} (#{cachedObj.m_PathID}) was retained in ephemeral SerializedFile.Objects.");
            }
        }
    }

    [Fact]
    public void ShaderAssetSession_BoundsDefaultOpenBundlesToAtMostTenAndSupportsByteAwareLruEviction()
    {
        Assert.Equal(10, Scene3DShaderAssetSession.DefaultMaxOpenBundles);

        string tempRoot = CreateTempDirectory("bounded_lru_bundles");
        try
        {
            const int bundleCount = 14;
            var bundlePaths = new string[bundleCount];
            var sfNames = new string[bundleCount];
            for (int i = 0; i < bundleCount; i++)
            {
                sfNames[i] = $"CAB-lru_bundle_{i:D2}";
                byte[] sfBytes = BuildSerializedFileWithObjects(
                    "2022.3.40f1",
                    [(ClassId: (int)ClassIDType.Mesh, TypeIndex: 0)],
                    [
                        (PathId: 3000L + i, TypeIndex: 0, Payload: BuildSerializedUnityMeshPayload(
                            $"Mesh_{i:D2}",
                            [(Center: NumericsVector3.Zero, Extent: NumericsVector3.One, TriOffset: 0, VertexOffset: 0)]))
                    ]);
                bundlePaths[i] = Path.Combine(tempRoot, $"lru_{i:D2}.bundle");
                File.WriteAllBytes(bundlePaths[i], BuildLz4UnityFsBundle([(sfNames[i], sfBytes, 4u)], blockSize: 4096));
            }

            string? Resolve(string name)
            {
                for (int i = 0; i < bundleCount; i++)
                {
                    if (string.Equals(name, sfNames[i], StringComparison.OrdinalIgnoreCase))
                    {
                        return bundlePaths[i];
                    }
                }
                return null;
            }

            // 1. DefaultMaxOpenBundles == 10 enforces <= 10 open bundles across 14 bundles.
            using (var mainManager = new AssetsManager { LazyLoading = true })
            using (var session = new Scene3DShaderAssetSession(mainManager, Resolve))
            {
                var meshes = Enumerable.Range(0, bundleCount).Select(i => new Scene3DUniqueMesh
                {
                    MeshIndex = i,
                    Name = $"Mesh_{i:D2}",
                    MeshSourceFileName = sfNames[i],
                    MeshOriginalPath = bundlePaths[i],
                    MeshPathId = 3000L + i,
                    FirstSubMesh = 0,
                    SubMeshCount = 1
                }).ToList();
                var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "LruCountTest", UniqueMeshes = meshes };

                for (int i = 0; i < bundleCount; i++)
                {
                    var prepared = session.TryPrepareMesh(snapshot, i, null, CancellationToken.None);
                    Assert.NotNull(prepared);
                    Assert.True(session.OpenBundleCount <= 10, $"Expected <= 10 open bundles, observed {session.OpenBundleCount}.");
                }

                Assert.Equal(10, session.OpenBundleCount);
                Assert.True(session.TotalEvictedBundleCount >= bundleCount - 10);
            }

            // 2. Tight byte budget triggers byte-aware LRU eviction well before hitting count cap of 10.
            using (var mainManager = new AssetsManager { LazyLoading = true })
            using (var byteBoundedSession = new Scene3DShaderAssetSession(
                mainManager,
                Resolve,
                maxOpenBundles: 10,
                isProjectScanComplete: null,
                maxOpenBundleBytes: 150 * 1024))
            {
                var meshes = Enumerable.Range(0, 6).Select(i => new Scene3DUniqueMesh
                {
                    MeshIndex = i,
                    Name = $"Mesh_{i:D2}",
                    MeshSourceFileName = sfNames[i],
                    MeshOriginalPath = bundlePaths[i],
                    MeshPathId = 3000L + i,
                    FirstSubMesh = 0,
                    SubMeshCount = 1
                }).ToList();
                var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "LruBytesTest", UniqueMeshes = meshes };

                for (int i = 0; i < 6; i++)
                {
                    var prepared = byteBoundedSession.TryPrepareMesh(snapshot, i, null, CancellationToken.None);
                    Assert.NotNull(prepared);
                }

                byteBoundedSession.TrimToCapacity();
                Assert.True(byteBoundedSession.TotalEvictedBundleCount > 0, "Expected byte-aware LRU eviction to evict older bundles.");
                Assert.True(byteBoundedSession.OpenBundleCount < 6, $"Expected < 6 open bundles under tight byte cap, observed {byteBoundedSession.OpenBundleCount}.");
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // =========================================================================
    // 7. End-to-End Streaming Assembler: Real LODGroups, Parallel Lazy Pass 2+3,
    //    GPU Occlusion Signature Toggle & Prepacked Split Mesh Upload Helper
    // =========================================================================

    [Fact]
    public void StreamingSceneAssembler_ExtractsRealLodGroupsDeterministicallyAndRoundTripsSqliteV30()
    {
        string tempRoot = CreateTempDirectory("streaming_lod_parallel");
        string isolatedTempDir = Path.Combine(tempRoot, "temp_spill");
        string projectDir = Path.Combine(tempRoot, "Project");
        string cacheDir = Path.Combine(tempRoot, "Cache");
        Directory.CreateDirectory(isolatedTempDir);
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);
        string previousTempDir = BundleFile.TemporaryDirectory;

        try
        {
            BundleFile.TemporaryDirectory = isolatedTempDir;

            // Build 3 external LZ4 mesh bundles (each containing a serialized Unity Mesh with valid SubMesh AABBs).
            var bundlePaths = new string[3];
            var sfNames = new string[3];
            for (int b = 0; b < 3; b++)
            {
                sfNames[b] = $"CAB-ext_mesh_{b}";
                byte[] meshPayload = BuildSerializedUnityMeshPayload(
                    name: $"ExtLodMesh_{b}",
                    subMeshes:
                    [
                        (Center: new NumericsVector3(b * 2f + 1f, 0.5f, 0f), Extent: new NumericsVector3(0.5f, 0.5f, 0.5f), TriOffset: 0, VertexOffset: 0)
                    ]);
                byte[] extSfBytes = BuildSerializedFileWithObjects(
                    "2022.3.40f1",
                    [(ClassId: (int)ClassIDType.Mesh, TypeIndex: 0)],
                    [(PathId: 500L + b, TypeIndex: 0, Payload: meshPayload)]);
                bundlePaths[b] = Path.Combine(projectDir, $"ext_mesh_{b}.bundle");
                File.WriteAllBytes(bundlePaths[b], BuildLz4UnityFsBundle([(sfNames[b], extSfBytes, 4u)], blockSize: 4096));
            }

            // Construct an in-memory scene graph referencing the 3 external meshes across two LODGroups:
            //   Group 0: LOD0 -> Rend0 (mesh 0), LOD1 -> Rend1 (mesh 1)
            //   Group 1: Empty LOD0, LOD1 -> Rend2 (mesh 2)
            using var mainManager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir };
            using var sceneMs = new MemoryStream(SyntheticSerializedFile.BuildTextAssets([(PathId: 1L, Name: "SceneStub", Script: "s")], out _));
            using var sceneFr = new FileReader(Path.Combine(projectDir, "CAB-streaming_lod_scene"), sceneMs);
            var sceneSf = new SerializedFile(sceneFr, mainManager);
            sceneSf.m_Externals.Add(new FileIdentifier { fileName = sfNames[0], pathName = sfNames[0] });
            sceneSf.m_Externals.Add(new FileIdentifier { fileName = sfNames[1], pathName = sfNames[1] });
            sceneSf.m_Externals.Add(new FileIdentifier { fileName = sfNames[2], pathName = sfNames[2] });
            mainManager.assetsFileList.Add(sceneSf);

            (GameObject Go, Transform Tr, MeshRenderer Rend) CreateSceneMeshNode(string name, long baseId, int extFileId, long meshPathId, NumericsVector3 pos)
            {
                var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
                go.assetsFile = sceneSf;
                go.m_PathID = baseId;
                go.m_Name = name;
                go.m_IsActive = true;
                go.m_Layer = 0;

                var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
                tr.assetsFile = sceneSf;
                tr.m_PathID = baseId + 1;
                tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sceneSf);
                tr.m_LocalPosition = new Vector3(pos.X, pos.Y, pos.Z);
                tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
                tr.m_LocalScale = new Vector3(1, 1, 1);
                tr.m_Children = Array.Empty<PPtr<Transform>>();
                tr.m_Father = new PPtr<Transform>(0, 0, sceneSf);

                var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
                mf.assetsFile = sceneSf;
                mf.m_PathID = baseId + 2;
                mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sceneSf);
                mf.m_Mesh = new PPtr<Mesh>(extFileId, meshPathId, sceneSf);

                var rend = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
                rend.assetsFile = sceneSf;
                rend.m_PathID = baseId + 3;
                rend.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sceneSf);
                rend.m_Enabled = true;
                rend.m_CastShadows = Renderer.ShadowCastingModeOn;
                rend.m_ReceiveShadows = 1;
                rend.m_LightmapIndex = 0xFFFF;
                rend.m_LightmapIndexDynamic = 0xFFFF;
                rend.m_Materials = Array.Empty<PPtr<Material>>();

                go.m_Transform = tr;
                go.m_MeshFilter = mf;
                go.m_MeshRenderer = rend;
                go.m_Components =
                [
                    new PPtr<Component>(0, tr.m_PathID, sceneSf),
                    new PPtr<Component>(0, mf.m_PathID, sceneSf),
                    new PPtr<Component>(0, rend.m_PathID, sceneSf)
                ];

                sceneSf.AddObject(go);
                sceneSf.AddObject(tr);
                sceneSf.AddObject(mf);
                sceneSf.AddObject(rend);
                return (go, tr, rend);
            }

            var root0 = CreateSceneMeshNode("Prop_LOD0", 100, extFileId: 1, meshPathId: 500L, new NumericsVector3(0, 0, 0));
            var root1 = CreateSceneMeshNode("Prop_LOD1", 200, extFileId: 2, meshPathId: 501L, new NumericsVector3(0, 0, 0));
            var root2 = CreateSceneMeshNode("Ceiling_LOD1", 300, extFileId: 3, meshPathId: 502L, new NumericsVector3(10, 5, 0));

            var lodGroup0 = (LODGroup)RuntimeHelpers.GetUninitializedObject(typeof(LODGroup));
            lodGroup0.assetsFile = sceneSf;
            lodGroup0.m_PathID = 900;
            lodGroup0.m_Enabled = true;
            lodGroup0.m_Size = 4f;
            lodGroup0.m_FadeMode = 0;
            lodGroup0.m_LocalReferencePoint = new Vector3(0, 1, 0);
            lodGroup0.m_LODs =
            [
                new LOD { screenRelativeHeight = 0.5f, renderers = [new PPtr<Renderer>(0, root0.Rend.m_PathID, sceneSf)] },
                new LOD { screenRelativeHeight = 0.1f, renderers = [new PPtr<Renderer>(0, root1.Rend.m_PathID, sceneSf)] }
            ];
            sceneSf.AddObject(lodGroup0);
            root0.Go.m_Components = [.. root0.Go.m_Components, new PPtr<Component>(0, lodGroup0.m_PathID, sceneSf)];

            var lodGroup1 = (LODGroup)RuntimeHelpers.GetUninitializedObject(typeof(LODGroup));
            lodGroup1.assetsFile = sceneSf;
            lodGroup1.m_PathID = 901;
            lodGroup1.m_Enabled = true;
            lodGroup1.m_Size = 6f;
            lodGroup1.m_FadeMode = 1;
            lodGroup1.m_LocalReferencePoint = new Vector3(0, 0, 0);
            lodGroup1.m_LODs =
            [
                new LOD { screenRelativeHeight = 0.6f, renderers = Array.Empty<PPtr<Renderer>>() }, // empty LOD0
                new LOD { screenRelativeHeight = 0.05f, renderers = [new PPtr<Renderer>(0, root2.Rend.m_PathID, sceneSf)] }
            ];
            sceneSf.AddObject(lodGroup1);
            root2.Go.m_Components = [.. root2.Go.m_Components, new PPtr<Component>(0, lodGroup1.m_PathID, sceneSf)];

            string? ResolveBundle(string name)
            {
                for (int b = 0; b < sfNames.Length; b++)
                {
                    if (string.Equals(name, sfNames[b], StringComparison.OrdinalIgnoreCase))
                    {
                        return bundlePaths[b];
                    }
                }
                return null;
            }

            // Build 3 times to confirm deterministic ordering and zero %TEMP% spills across parallel Pass 2+3.
            Scene3DPreviewSnapshot? firstSnapshot = null;
            for (int run = 0; run < 3; run++)
            {
                var snapshot = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
                    mainAssetsManager: mainManager,
                    descriptor: null,
                    alreadyLoadedRoots: [root0.Go, root1.Go, root2.Go],
                    sceneTitle: "StreamingLodScene",
                    entireScene: true,
                    targetSubtreeGameObjectPathId: 0,
                    resolveDiskPathByFileName: ResolveBundle,
                    shouldPreserveMaterialTextureAlpha: static (_, _) => false,
                    cancellationToken: CancellationToken.None);

                Assert.NotNull(snapshot);
                Assert.Empty(Directory.GetFiles(isolatedTempDir));
                Assert.Equal(0, snapshot!.SkippedLodRendererCount);
                Assert.Equal(3, snapshot.Items.Count);
                Assert.NotNull(snapshot.LodGroups);
                Assert.Equal(2, snapshot.LodGroups!.Count);

                var item0 = Assert.Single(snapshot.Items, i => i.Name == "Prop_LOD0");
                var item1 = Assert.Single(snapshot.Items, i => i.Name == "Prop_LOD1");
                var item2 = Assert.Single(snapshot.Items, i => i.Name == "Ceiling_LOD1");
                Assert.Equal(0, item0.LodGroupIndex);
                Assert.Equal(1u << 0, item0.LodMask);
                Assert.Equal(0, item1.LodGroupIndex);
                Assert.Equal(1u << 1, item1.LodMask);
                Assert.Equal(1, item2.LodGroupIndex);
                Assert.Equal(1u << 1, item2.LodMask);

                if (firstSnapshot == null)
                {
                    firstSnapshot = snapshot;
                }
                else
                {
                    Assert.Equal(
                        firstSnapshot.Items.Select(static i => (i.Name, i.MeshIndex, i.LodGroupIndex, i.LodMask, i.WorldMin, i.WorldMax)),
                        snapshot.Items.Select(static i => (i.Name, i.MeshIndex, i.LodGroupIndex, i.LodMask, i.WorldMin, i.WorldMax)));
                    Assert.Equal(
                        firstSnapshot.UniqueMeshes.Select(static m => (m.Name, m.MeshPathId, m.LocalMin, m.LocalMax)),
                        snapshot.UniqueMeshes.Select(static m => (m.Name, m.MeshPathId, m.LocalMin, m.LocalMax)));
                }
            }

            // SQLite v30 round-trip preserves LodGroups and per-item LodGroupIndex/LodMask cleanly.
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var sqlite = new SQLiteProjectIndexCache(cacheDir);
            string sig = sqlite.GetFolderSignature(scan);
            Assert.True(sqlite.SaveIndexCache(projectDir, sig, scan, "2022.3.40f1", new List<AssetHandle>(), preserveSemanticRelations: false));
            Assert.True(sqlite.SaveCachedScene3DLayout(projectDir, sig, "streaming_lod_scene", firstSnapshot!));
            Assert.True(sqlite.TryLoadCachedScene3DLayout(projectDir, sig, "streaming_lod_scene", out var cachedLayout));
            Assert.NotNull(cachedLayout);
            var rebuilt = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(cachedLayout!, CancellationToken.None);
            Assert.NotNull(rebuilt.LodGroups);
            Assert.Equal(2, rebuilt.LodGroups!.Count);
            Assert.Equal(firstSnapshot!.Items.Select(static i => (i.Name, i.LodGroupIndex, i.LodMask)),
                rebuilt.Items.Select(static i => (i.Name, i.LodGroupIndex, i.LodMask)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            BundleFile.TemporaryDirectory = previousTempDir;
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void Scene3DShaderRenderSignature_TracksEnableGpuOcclusionCulling_AndBuildPrepackedFromPayloadProducesSplitStreams()
    {
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "SignatureScene" };
        var requestBase = new Scene3DShaderViewRequest(
            ViewRightHanded: System.Numerics.Matrix4x4.Identity,
            ProjectionOpenGl: System.Numerics.Matrix4x4.Identity,
            EyeRightHanded: NumericsVector3.Zero,
            PixelWidth: 640,
            PixelHeight: 360,
            Snapshot: snapshot,
            Items: Array.Empty<Scene3DShaderViewItem>(),
            EnableGpuOcclusionCulling: false);

        var optsOff = Scene3DShaderRenderOptions.UnifiedDefault with { EnableGpuOcclusionCulling = false };
        var optsOn = Scene3DShaderRenderOptions.UnifiedDefault with { EnableGpuOcclusionCulling = true };

        int sigOff = MainWindow.ComputeScene3DShaderRenderSignature(requestBase, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>(), optsOff);
        int sigOn = MainWindow.ComputeScene3DShaderRenderSignature(requestBase with { EnableGpuOcclusionCulling = true }, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>(), optsOn);
        Assert.NotEqual(sigOff, sigOn);

        // BuildPrepackedFromPayload produces a prepacked split mesh matching reference interleaved conversion bit-for-bit.
        var mesh = CreateSyntheticUnityMesh(
            includeNormals: true,
            includeTangents: false,
            includePartialMissingTangent: false,
            includeColors: false,
            hdrColors: false,
            includeUv1: true,
            includeUv2To7: false,
            uv0Components: 2,
            includeSkinning: false,
            subMeshCount: 1,
            includeNonFiniteValues: false);
        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, 0, 1);
        Assert.True(payload.IsValid);

        var prepared = MainWindow.BuildPrepackedFromPayload(payload);
        Assert.NotNull(prepared.PrepackedSplit);
        var refConverted = Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
        AssertSplitMatchesBuiltVerticesBitExact(prepared.PrepackedSplit!, refConverted.Vertices, refConverted.Indices, expectExtended: false);
    }

    [Fact]
    public void TryPrepareMaterial_ReusesCachedShaderPreviewReader_WithoutRedecodingShaderFromDisk()
    {
        string bundlePath = UnityFixtureCorpus.File(Fixture60003RelativePath);
        string? materialSfName = null;
        long materialPathId = 0;
        string materialName = string.Empty;

        using (var probeScope = Scene3DEphemeralBundleReader.Open(bundlePath, serializedFilesOnly: false, lazyBlockDecompression: true))
        {
            Assert.NotNull(probeScope);
            foreach (var sf in probeScope!.SerializedFiles)
            {
                foreach (var info in sf.m_Objects)
                {
                    if (info.classID != (int)ClassIDType.Material)
                    {
                        continue;
                    }

                    var mat = probeScope.MaterializeObject<Material>(sf.fileName, info.m_PathID, cacheInSerializedFile: false);
                    if (mat != null && mat.m_Shader != null && !mat.m_Shader.IsNull)
                    {
                        materialSfName = sf.fileName;
                        materialPathId = info.m_PathID;
                        materialName = mat.m_Name ?? "FixtureMat";
                        break;
                    }
                }
                if (materialPathId != 0)
                {
                    break;
                }
            }
        }

        Assert.False(string.IsNullOrEmpty(materialSfName), "Expected at least one Material referencing a Shader in the fixture bundle.");

        var item = new Scene3DRenderItem
        {
            Index = 0,
            Name = materialName,
            MaterialName = materialName,
            MaterialSourceFileName = materialSfName!,
            MaterialPathId = materialPathId,
            SourceFileName = materialSfName!,
            IsActive = true
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "CachedReaderFastPath",
            Items = [item],
            UniqueMeshes = Array.Empty<Scene3DUniqueMesh>(),
            BoundsMin = new NumericsVector3(-1f),
            BoundsMax = new NumericsVector3(1f),
            FocusBoundsMin = new NumericsVector3(-1f),
            FocusBoundsMax = new NumericsVector3(1f)
        };

        var cache = new ShaderPreviewSceneCache();
        using var mainManager = new AssetsManager { LazyLoading = true };
        Func<string, string?> resolveDisk = file =>
            string.Equals(file, materialSfName, StringComparison.OrdinalIgnoreCase) ? bundlePath : null;

        PreparedScene3DShaderMaterial? firstPrepared;
        using (var session1 = new Scene3DShaderAssetSession(mainManager, resolveDisk, Scene3DShaderAssetSession.DefaultMaxOpenBundles, () => true))
        {
            firstPrepared = session1.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
            Assert.NotNull(firstPrepared);
            Assert.Equal(1, session1.TotalShaderDiskDecodeCount);
            Assert.Equal(1, cache.ReaderCount);

            for (int i = 0; i < 4; i++)
            {
                var repeat = session1.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
                Assert.NotNull(repeat);
                Assert.Equal(firstPrepared!.Scene.ShaderName, repeat!.Scene.ShaderName);
                Assert.Equal(firstPrepared.Scene.Operations.Count, repeat.Scene.Operations.Count);
            }

            // Repeated material preparations sharing the cached ShaderPreviewReader must NOT re-read Shader from disk.
            Assert.Equal(1, session1.TotalShaderDiskDecodeCount);
        }

        // A brand-new session reusing the warm ShaderPreviewSceneCache must incur ZERO Shader disk decodes.
        using (var session2 = new Scene3DShaderAssetSession(mainManager, resolveDisk, Scene3DShaderAssetSession.DefaultMaxOpenBundles, () => true))
        {
            var warmPrepared = session2.TryPrepareMaterial(snapshot, item, cache, CancellationToken.None);
            Assert.NotNull(warmPrepared);
            Assert.Equal(firstPrepared!.Scene.ShaderName, warmPrepared!.Scene.ShaderName);
            Assert.Equal(0, session2.TotalShaderDiskDecodeCount);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void AssertDirectSplitMatchesReferenceBitExact(
        Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        bool expectExtended)
    {
        var direct = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(mesh, firstSubMesh, subMeshCount);
        var refBuilt = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, firstSubMesh, subMeshCount);
        AssertSplitMatchesBuiltVerticesBitExact(direct, refBuilt.Vertices, refBuilt.Indices, expectExtended);
    }

    private static void AssertSplitMatchesBuiltVerticesBitExact(
        ShaderPreviewRenderer.PrepackedSplitSceneMesh direct,
        ShaderPreviewRenderer.Vertex[] refVertices,
        uint[] refIndices,
        bool expectExtended)
    {
        ShaderPreviewRenderer.PackSplitStreams(refVertices, out var refStream0, out var refStream1, out var refStream2, out bool refIsExtended);
        Assert.Equal(expectExtended, refIsExtended);
        Assert.Equal(refIsExtended, direct.IsExtended);

        var expectedMin = new NumericsVector3(float.PositiveInfinity);
        var expectedMax = new NumericsVector3(float.NegativeInfinity);
        for (int i = 0; i < refVertices.Length; i++)
        {
            var p = refVertices[i].Position;
            if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
            {
                var v = new NumericsVector3(p.X, p.Y, p.Z);
                expectedMin = NumericsVector3.Min(expectedMin, v);
                expectedMax = NumericsVector3.Max(expectedMax, v);
            }
        }
        if (!float.IsFinite(expectedMin.X) || !float.IsFinite(expectedMax.X))
        {
            expectedMin = new NumericsVector3(-0.5f);
            expectedMax = new NumericsVector3(0.5f);
        }

        AssertPrepackedSplitEqualBitExact(
            new ShaderPreviewRenderer.PrepackedSplitSceneMesh(refStream0, refStream1, refStream2, refIndices, expectedMin, expectedMax),
            direct);
    }

    private static void AssertPrepackedSplitEqualBitExact(
        ShaderPreviewRenderer.PrepackedSplitSceneMesh expected,
        ShaderPreviewRenderer.PrepackedSplitSceneMesh actual)
    {
        Assert.Equal(expected.Stream0.Length, actual.Stream0.Length);
        Assert.Equal(expected.Stream1.Length, actual.Stream1.Length);
        Assert.Equal(expected.Stream2 == null, actual.Stream2 == null);
        Assert.Equal(expected.Indices.Length, actual.Indices.Length);

        Assert.True(
            MemoryMarshal.AsBytes(expected.Stream0.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.Stream0.AsSpan())),
            "Stream0 bytes diverged from reference PackSplitStreams.");
        Assert.True(
            MemoryMarshal.AsBytes(expected.Stream1.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.Stream1.AsSpan())),
            "Stream1 bytes diverged from reference PackSplitStreams.");
        if (expected.Stream2 != null)
        {
            Assert.True(
                MemoryMarshal.AsBytes(expected.Stream2.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.Stream2.AsSpan())),
                "Stream2 bytes diverged from reference PackSplitStreams.");
        }
        Assert.True(
            MemoryMarshal.AsBytes(expected.Indices.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.Indices.AsSpan())),
            "Indices bytes diverged from reference.");

        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.LocalMin.X), BitConverter.SingleToUInt32Bits(actual.LocalMin.X));
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.LocalMin.Y), BitConverter.SingleToUInt32Bits(actual.LocalMin.Y));
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.LocalMin.Z), BitConverter.SingleToUInt32Bits(actual.LocalMin.Z));
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.LocalMax.X), BitConverter.SingleToUInt32Bits(actual.LocalMax.X));
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.LocalMax.Y), BitConverter.SingleToUInt32Bits(actual.LocalMax.Y));
        Assert.Equal(BitConverter.SingleToUInt32Bits(expected.LocalMax.Z), BitConverter.SingleToUInt32Bits(actual.LocalMax.Z));
    }

    private static Mesh CreateSyntheticUnityMesh(
        bool includeNormals,
        bool includeTangents,
        bool includePartialMissingTangent,
        bool includeColors,
        bool hdrColors,
        bool includeUv1,
        bool includeUv2To7,
        int uv0Components,
        bool includeSkinning,
        int subMeshCount,
        bool includeNonFiniteValues)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "SyntheticMesh";
        var processedField = typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic);
        processedField!.SetValue(mesh, true);

        int vertsPerSub = 4;
        int vCount = subMeshCount * vertsPerSub;
        mesh.m_VertexCount = vCount;
        mesh.m_Vertices = new float[vCount * 3];
        mesh.m_Normals = includeNormals ? new float[vCount * 3] : null;
        mesh.m_Tangents = includeTangents ? new float[vCount * 4] : null;
        mesh.m_Colors = includeColors ? new float[vCount * 4] : null;
        mesh.m_UV0 = new float[vCount * uv0Components];
        mesh.m_UV1 = includeUv1 ? new float[vCount * 2] : null;
        if (includeUv2To7)
        {
            mesh.m_UV2 = new float[vCount * 2];
            mesh.m_UV3 = new float[vCount * 3];
            mesh.m_UV7 = new float[vCount * 4];
        }
        if (includeSkinning)
        {
            mesh.m_Skin = new BoneWeights4[vCount];
        }

        mesh.m_Indices = new List<uint>(subMeshCount * 6);
        mesh.m_SubMeshes = new SubMesh[subMeshCount];

        for (int s = 0; s < subMeshCount; s++)
        {
            int vBase = s * vertsPerSub;
            float ox = s * 3.0f;
            float oy = s * 0.5f;
            (float X, float Y, float Z, float U, float V)[] quad =
            [
                (ox + 0f, oy + 0f, 0.25f, 0f, 0f),
                (ox + 1.5f, oy + 0f, 0.5f, 1f, 0f),
                (ox + 1.5f, oy + 1.25f, -0.25f, 1f, 1f),
                (ox + 0f, oy + 1.25f, 0.1f, 0f, 1f)
            ];

            for (int q = 0; q < vertsPerSub; q++)
            {
                int v = vBase + q;
                mesh.m_Vertices[v * 3 + 0] = (includeNonFiniteValues && s == 0 && q == 3) ? float.NaN : quad[q].X;
                mesh.m_Vertices[v * 3 + 1] = quad[q].Y;
                mesh.m_Vertices[v * 3 + 2] = quad[q].Z;

                if (mesh.m_Normals != null)
                {
                    mesh.m_Normals[v * 3 + 0] = 0.2f;
                    mesh.m_Normals[v * 3 + 1] = 0.9f;
                    mesh.m_Normals[v * 3 + 2] = -0.35f;
                }

                if (mesh.m_Tangents != null)
                {
                    if (includePartialMissingTangent && (v & 1) == 1)
                    {
                        mesh.m_Tangents[v * 4 + 0] = 0f;
                        mesh.m_Tangents[v * 4 + 1] = 0f;
                        mesh.m_Tangents[v * 4 + 2] = 0f;
                        mesh.m_Tangents[v * 4 + 3] = 0f;
                    }
                    else
                    {
                        mesh.m_Tangents[v * 4 + 0] = 1f;
                        mesh.m_Tangents[v * 4 + 1] = 0f;
                        mesh.m_Tangents[v * 4 + 2] = 0f;
                        mesh.m_Tangents[v * 4 + 3] = (v % 3 == 0) ? -1f : 1f;
                    }
                }

                if (mesh.m_Colors != null)
                {
                    if (hdrColors)
                    {
                        mesh.m_Colors[v * 4 + 0] = 1.75f;
                        mesh.m_Colors[v * 4 + 1] = 0.3333f;
                        mesh.m_Colors[v * 4 + 2] = 0.25f;
                        mesh.m_Colors[v * 4 + 3] = 1.0f;
                    }
                    else
                    {
                        mesh.m_Colors[v * 4 + 0] = 128f / 255f;
                        mesh.m_Colors[v * 4 + 1] = 64f / 255f;
                        mesh.m_Colors[v * 4 + 2] = 255f / 255f;
                        mesh.m_Colors[v * 4 + 3] = 255f / 255f;
                    }
                }

                mesh.m_UV0[v * uv0Components + 0] = quad[q].U;
                mesh.m_UV0[v * uv0Components + 1] = quad[q].V;
                if (uv0Components > 2) mesh.m_UV0[v * uv0Components + 2] = 0.42f;
                if (uv0Components > 3) mesh.m_UV0[v * uv0Components + 3] = 0.84f;

                if (mesh.m_UV1 != null)
                {
                    mesh.m_UV1[v * 2 + 0] = quad[q].U * 0.5f + 0.25f;
                    mesh.m_UV1[v * 2 + 1] = quad[q].V * 0.5f + 0.125f;
                }

                if (includeUv2To7)
                {
                    mesh.m_UV2![v * 2 + 0] = 0.1f * (v + 1);
                    mesh.m_UV2[v * 2 + 1] = 0.2f * (v + 1);
                    mesh.m_UV3![v * 3 + 0] = 0.3f;
                    mesh.m_UV3[v * 3 + 1] = 0.4f;
                    mesh.m_UV3[v * 3 + 2] = 0.5f;
                    mesh.m_UV7![v * 4 + 0] = 1f;
                    mesh.m_UV7[v * 4 + 1] = 2f;
                    mesh.m_UV7[v * 4 + 2] = 3f;
                    mesh.m_UV7[v * 4 + 3] = 4f;
                }

                if (mesh.m_Skin != null)
                {
                    mesh.m_Skin[v] = new BoneWeights4
                    {
                        weight = [0.6f, 0.3f, 0.1f, 0f],
                        boneIndex = [2, 5, 11, 0]
                    };
                }
            }

            mesh.m_Indices.Add((uint)(vBase + 0));
            mesh.m_Indices.Add((uint)(vBase + 1));
            mesh.m_Indices.Add((uint)(vBase + 2));
            mesh.m_Indices.Add((uint)(vBase + 0));
            mesh.m_Indices.Add((uint)(vBase + 2));
            mesh.m_Indices.Add((uint)(vBase + 3));

            mesh.m_SubMeshes[s] = new SubMesh
            {
                firstByte = (uint)(s * 6 * 2),
                indexCount = 6,
                topology = GfxPrimitiveType.Triangles,
                baseVertex = 0,
                firstVertex = (uint)vBase,
                vertexCount = (uint)vertsPerSub
            };
        }

        return mesh;
    }

    private static byte[] BuildSerializedUnityMeshPayload(
        string name,
        (NumericsVector3 Center, NumericsVector3 Extent, int TriOffset, int VertexOffset)[] subMeshes)
    {
        int totalVerts = subMeshes.Length * 3;
        int totalIndices = subMeshes.Length * 3;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // NamedObject.m_Name
        WriteAlignedString(bw, ms, name);

        // m_SubMeshes (Unity 2022.3 format: firstByte, indexCount, topology, baseVertex, firstVertex, vertexCount, localAABB)
        bw.Write(subMeshes.Length);
        for (int s = 0; s < subMeshes.Length; s++)
        {
            var sm = subMeshes[s];
            bw.Write((uint)(sm.TriOffset * 2)); // firstByte (16-bit indices)
            bw.Write(3u); // indexCount
            bw.Write((int)GfxPrimitiveType.Triangles); // topology
            bw.Write(0u); // baseVertex
            bw.Write((uint)sm.VertexOffset); // firstVertex
            bw.Write(3u); // vertexCount
            // AABB: m_Center + m_Extent
            bw.Write(sm.Center.X);
            bw.Write(sm.Center.Y);
            bw.Write(sm.Center.Z);
            bw.Write(sm.Extent.X);
            bw.Write(sm.Extent.Y);
            bw.Write(sm.Extent.Z);
        }

        // m_Shapes (BlendShapeData >= 4.3: vertices, shapes, channels, fullWeights)
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);

        // m_BindPose, m_BoneNameHashes, m_RootBoneNameHash
        bw.Write(0);
        bw.Write(0);
        bw.Write(0u);

        // 2019+: m_BonesAABB, m_VariableBoneCountWeights
        bw.Write(0);
        bw.Write(0);

        // m_MeshCompression, m_IsReadable, m_KeepVertices, m_KeepIndices + align
        bw.Write((byte)0);
        bw.Write((byte)1);
        bw.Write((byte)1);
        bw.Write((byte)1);
        AlignStream(bw, ms, 4);

        // m_IndexFormat = 0 (16-bit)
        bw.Write(0);

        // m_IndexBuffer (byte count + uint16 indices + align)
        bw.Write(totalIndices * 2);
        for (int i = 0; i < totalIndices; i++)
        {
            bw.Write((ushort)i);
        }
        AlignStream(bw, ms, 4);

        // m_VertexData (Unity 2022.3: m_VertexCount, m_Channels[14], m_DataSize)
        bw.Write((uint)totalVerts);
        bw.Write(14); // standard Unity 2018+ 14 channels
        for (int ch = 0; ch < 14; ch++)
        {
            switch (ch)
            {
                case 0: // Position: stream 0, offset 0, Float32 (0), dim 3
                    bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);
                    break;
                case 1: // Normal: stream 0, offset 12, Float32 (0), dim 3
                    bw.Write((byte)0); bw.Write((byte)12); bw.Write((byte)0); bw.Write((byte)3);
                    break;
                case 4: // UV0: stream 0, offset 24, Float32 (0), dim 2
                    bw.Write((byte)0); bw.Write((byte)24); bw.Write((byte)0); bw.Write((byte)2);
                    break;
                default:
                    bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
                    break;
            }
        }

        // Stream 0 data: 32 bytes/vertex (pos 12B + normal 12B + uv0 8B)
        int vertexDataBytes = totalVerts * 32;
        bw.Write(vertexDataBytes);
        for (int s = 0; s < subMeshes.Length; s++)
        {
            var c = subMeshes[s].Center;
            (float X, float Y, float Z, float U, float V)[] tri =
            [
                (c.X + 0f, c.Y + 0f, c.Z + 0f, 0f, 0f),
                (c.X + 1f, c.Y + 0f, c.Z + 0.25f, 1f, 0f),
                (c.X + 0.5f, c.Y + 1f, c.Z - 0.25f, 0.5f, 1f)
            ];
            for (int k = 0; k < 3; k++)
            {
                bw.Write(tri[k].X);
                bw.Write(tri[k].Y);
                bw.Write(tri[k].Z);
                bw.Write(0f);
                bw.Write(0f);
                bw.Write(1f);
                bw.Write(tri[k].U);
                bw.Write(tri[k].V);
            }
        }
        AlignStream(bw, ms, 4);

        // m_CompressedMesh (Unity 5+: 11 packed vectors + m_UVInfo)
        WriteEmptyPackedFloatVector(bw); // m_Vertices
        WriteEmptyPackedFloatVector(bw); // m_UV
        WriteEmptyPackedFloatVector(bw); // m_Normals
        WriteEmptyPackedFloatVector(bw); // m_Tangents
        WriteEmptyPackedIntVector(bw); // m_Weights
        WriteEmptyPackedIntVector(bw); // m_NormalSigns
        WriteEmptyPackedIntVector(bw); // m_TangentSigns
        WriteEmptyPackedFloatVector(bw); // m_FloatColors
        WriteEmptyPackedIntVector(bw); // m_BoneIndices
        WriteEmptyPackedIntVector(bw); // m_Triangles
        bw.Write(0u); // m_UVInfo

        // m_LocalAABB (6 floats)
        bw.Write(0f); bw.Write(0f); bw.Write(0f);
        bw.Write(1f); bw.Write(1f); bw.Write(1f);

        // m_MeshUsageFlags, m_CookingOptions (2022.1+)
        bw.Write(0);
        bw.Write(0);

        // m_BakedConvexCollisionMesh, m_BakedTriangleCollisionMesh
        bw.Write(0);
        bw.Write(0);

        // m_MeshMetrics[2]
        bw.Write(1f);
        bw.Write(1f);

        // m_StreamData (offset: ulong, size: uint, path: aligned string)
        bw.Write(0UL);
        bw.Write(0u);
        WriteAlignedString(bw, ms, string.Empty);

        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteEmptyPackedFloatVector(BinaryWriter bw)
    {
        bw.Write(0u); // m_NumItems
        bw.Write(0f); // m_Range
        bw.Write(0f); // m_Start
        bw.Write(0);  // m_Data length
        bw.Write((byte)0); // m_BitSize
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // align 4
    }

    private static void WriteEmptyPackedIntVector(BinaryWriter bw)
    {
        bw.Write(0u); // m_NumItems
        bw.Write(0);  // m_Data length
        bw.Write((byte)0); // m_BitSize
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // align 4
    }

    private static byte[] BuildSerializedFileWithObjects(
        string unityVersion,
        (int ClassId, int TypeIndex)[] types,
        (long PathId, int TypeIndex, byte[] Payload)[] objects)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        const int headerSize = 48;
        bw.Write(new byte[headerSize]);

        bw.Write(Encoding.UTF8.GetBytes(unityVersion + "\0"));
        bw.Write(19); // StandaloneWindows64
        bw.Write((byte)0); // m_EnableTypeTree = false

        bw.Write(types.Length);
        for (int t = 0; t < types.Length; t++)
        {
            bw.Write(types[t].ClassId);
            bw.Write((byte)0); // m_IsStrippedType
            bw.Write((short)-1); // m_ScriptTypeIndex
            bw.Write(new byte[16]); // m_OldTypeHash
        }

        bw.Write(objects.Length);
        long start = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            AlignStream(bw, ms, 4);
            bw.Write(objects[i].PathId);
            bw.Write(start);
            bw.Write((uint)objects[i].Payload.Length);
            bw.Write(objects[i].TypeIndex);
            start += (objects[i].Payload.Length + 7) & ~7;
        }

        bw.Write(0); // script types
        bw.Write(0); // externals
        bw.Write(0); // ref types
        bw.Write((byte)0); // userInformation
        uint metadataSize = (uint)(ms.Position - headerSize);
        AlignStream(bw, ms, 16);
        long dataOffset = ms.Position;

        for (int i = 0; i < objects.Length; i++)
        {
            bw.Write(objects[i].Payload);
            while ((ms.Position - dataOffset) % 8 != 0)
            {
                bw.Write((byte)0);
            }
        }

        bw.Flush();
        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static byte[] BuildLz4UnityFsBundle((string Path, byte[] Payload, uint Flags)[] nodes, int blockSize)
    {
        using var combined = new MemoryStream();
        var dirEntries = new List<(long Offset, long Size, uint Flags, string Path)>(nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
        {
            long off = combined.Position;
            combined.Write(nodes[i].Payload, 0, nodes[i].Payload.Length);
            dirEntries.Add((off, nodes[i].Payload.Length, nodes[i].Flags, nodes[i].Path));
        }

        byte[] raw = combined.ToArray();
        var blocks = new List<(uint Uncomp, uint Comp, ushort Flags, byte[] Data)>();
        for (int offset = 0; offset < raw.Length; offset += blockSize)
        {
            int len = Math.Min(blockSize, raw.Length - offset);
            byte[] encoded = new byte[LZ4Codec.MaximumOutputSize(len)];
            int compLen = LZ4Codec.Encode(raw, offset, len, encoded, 0, encoded.Length, LZ4Level.L00_FAST);
            if (compLen > 0 && compLen < len)
            {
                blocks.Add(((uint)len, (uint)compLen, (ushort)CompressionType.Lz4, encoded[..compLen]));
            }
            else
            {
                blocks.Add(((uint)len, (uint)len, (ushort)CompressionType.None, raw[offset..(offset + len)]));
            }
        }

        byte[] blockInfo;
        using (var biMs = new MemoryStream())
        {
            biMs.Write(new byte[16]); // hash
            WriteInt32BE(biMs, blocks.Count);
            for (int i = 0; i < blocks.Count; i++)
            {
                WriteUInt32BE(biMs, blocks[i].Uncomp);
                WriteUInt32BE(biMs, blocks[i].Comp);
                WriteUInt16BE(biMs, blocks[i].Flags);
            }
            WriteInt32BE(biMs, dirEntries.Count);
            for (int i = 0; i < dirEntries.Count; i++)
            {
                WriteInt64BE(biMs, dirEntries[i].Offset);
                WriteInt64BE(biMs, dirEntries[i].Size);
                WriteUInt32BE(biMs, dirEntries[i].Flags);
                biMs.Write(Encoding.UTF8.GetBytes(dirEntries[i].Path));
                biMs.WriteByte(0);
            }
            blockInfo = biMs.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
        WriteUInt32BE(ms, 6u);
        ms.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
        ms.Write(Encoding.ASCII.GetBytes("2022.3.40f1\0"));
        long sizePos = ms.Position;
        WriteInt64BE(ms, 0L);
        WriteUInt32BE(ms, (uint)blockInfo.Length);
        WriteUInt32BE(ms, (uint)blockInfo.Length);
        WriteUInt32BE(ms, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined);
        ms.Write(blockInfo);
        for (int i = 0; i < blocks.Count; i++)
        {
            ms.Write(blocks[i].Data);
        }

        byte[] result = ms.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan((int)sizePos, 8), result.Length);
        return result;
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(((i / 16) + seed) & 0xFF);
        }
        return data;
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        stream.Position = 0;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        AlignStream(bw, ms, 4);
    }

    private static void AlignStream(BinaryWriter bw, MemoryStream ms, int alignment)
    {
        while (ms.Position % alignment != 0)
        {
            bw.Write((byte)0);
        }
    }

    private static void WriteUInt16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteInt32BE(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
    private static void WriteUInt32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
    private static void WriteInt64BE(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"AssetStudio_FastLoad_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
