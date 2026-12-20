#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class CustomUnityForkTypeTreeTests
    {
        private static readonly byte[] TextureCustomHash = Enumerable.Range(0x21, 16).Select(i => (byte)i).ToArray();
        private static readonly byte[] AssetBundleCustomHash = Enumerable.Range(0x51, 16).Select(i => (byte)i).ToArray();

        #region Project-Wide (classID, oldTypeHash) TypeTree Learning

        [Fact]
        public void LearnedTypeTree_StrippedFileLoadedAfterTypeTreeFile_ResolvesByExactOldTypeHash()
        {
            var customTextureTree = BuildCustomTexture2DTypeTree();
            byte[] texPayloadA = BuildCustomTexture2DPayload("Tex_Source", 64, 32, textureGroup: 7, filterMode: 2, streamPath: "archive:/cab/res.resS");
            byte[] texPayloadB = BuildCustomTexture2DPayload("Tex_Stripped", 128, 256, textureGroup: 11, filterMode: 1, streamPath: "shared.resS");

            byte[] withTreeBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(28, TextureCustomHash, customTextureTree)],
                objects: [(100L, 0, texPayloadA)]);

            byte[] strippedBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: false,
                types: [(28, TextureCustomHash, null)],
                objects: [(200L, 0, texPayloadB)]);

            var manager = new AssetsManager();
            try
            {
                var sfWithTree = LoadSerializedFileFromMemory(manager, "bundle_a.assets", withTreeBytes);
                Assert.Equal(1, manager.TypeTreeStore.LearnedTypeTreeCount);

                var sfStripped = LoadSerializedFileFromMemory(manager, "resources.assets", strippedBytes);
                var strippedType = sfStripped.m_Types[0];
                Assert.False(strippedType.HasEmbeddedTypeTree);
                Assert.NotNull(strippedType.m_Type);
                Assert.Same(sfWithTree.m_Types[0].m_Type!.m_Nodes, strippedType.m_Type!.m_Nodes);

                var objReader = new ObjectReader(sfStripped.reader, sfStripped, sfStripped.m_Objects[0]);
                var texture = new Texture2D(objReader);
                Assert.Equal("Tex_Stripped", texture.m_Name);
                Assert.Equal(128, texture.m_Width);
                Assert.Equal(256, texture.m_Height);
                Assert.Equal(TextureFormat.RGBA32, texture.m_TextureFormat);
                Assert.Equal(1, texture.m_TextureSettings.m_FilterMode);
                Assert.NotNull(texture.m_StreamData);
                Assert.Equal("shared.resS", texture.m_StreamData!.path);
            }
            finally
            {
                manager.Clear();
            }
        }

        [Fact]
        public void LearnedTypeTree_StrippedFileLoadedBeforeTypeTreeFile_BackfillsAutomaticallyAndRespectsReset()
        {
            var customTextureTree = BuildCustomTexture2DTypeTree();
            byte[] texPayloadStripped = BuildCustomTexture2DPayload("Tex_EarlyStripped", 512, 512, textureGroup: 3, filterMode: 2, streamPath: "early.resS");
            byte[] texPayloadLater = BuildCustomTexture2DPayload("Tex_LaterBundle", 16, 16, textureGroup: 1, filterMode: 0, streamPath: "");

            byte[] strippedBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: false,
                types: [(28, TextureCustomHash, null)],
                objects: [(300L, 0, texPayloadStripped)]);

            byte[] laterWithTreeBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(28, TextureCustomHash, customTextureTree)],
                objects: [(400L, 0, texPayloadLater)]);

            var manager = new AssetsManager();
            try
            {
                // All-zero hash must never be registered or resolved
                Assert.False(manager.TypeTreeStore.RegisterLearnedTypeTree(28, new byte[16], customTextureTree));
                Assert.Equal(0, manager.TypeTreeStore.LearnedTypeTreeCount);

                // Load stripped file BEFORE any TypeTree-enabled sibling loads
                var sfStripped = LoadSerializedFileFromMemory(manager, "resources.assets", strippedBytes);
                Assert.Null(sfStripped.m_Types[0].m_Type);

                // Now load TypeTree-enabled sibling -> automatically backfills the earlier stripped SerializedType
                var sfLater = LoadSerializedFileFromMemory(manager, "bundle_later.assets", laterWithTreeBytes);
                Assert.Equal(1, manager.TypeTreeStore.LearnedTypeTreeCount);
                Assert.NotNull(sfStripped.m_Types[0].m_Type);
                Assert.False(sfStripped.m_Types[0].HasEmbeddedTypeTree);
                Assert.Same(sfLater.m_Types[0].m_Type!.m_Nodes, sfStripped.m_Types[0].m_Type!.m_Nodes);

                var objReader = new ObjectReader(sfStripped.reader, sfStripped, sfStripped.m_Objects[0]);
                var tex = new Texture2D(objReader);
                Assert.Equal("Tex_EarlyStripped", tex.m_Name);
                Assert.Equal(512, tex.m_Width);
                Assert.Equal(512, tex.m_Height);
                Assert.NotNull(tex.m_StreamData);
                Assert.Equal("early.resS", tex.m_StreamData!.path);

                // ClearLearnedTypeTrees isolates subsequent lookups
                manager.TypeTreeStore.ClearLearnedTypeTrees();
                Assert.Equal(0, manager.TypeTreeStore.LearnedTypeTreeCount);
                Assert.False(manager.TypeTreeStore.TryGetLearnedTypeTree(28, TextureCustomHash, out _));
            }
            finally
            {
                manager.Clear();
            }
        }

        #endregion

        #region AssetBundle Custom Layout

        [Fact]
        public void AssetBundle_PathFlagsBeforePreloadAndExtraMaps_ParsesPreloadAndContainerCleanly()
        {
            var tree = BuildCustomAssetBundleTypeTree();
            Assert.True(TypeTreeLayoutHelper.HasCustomAssetBundleLayout(tree));

            byte[] payload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(bw, ms, "custom_bundle_root");
                bw.Write(0x1234); // m_PathFlags BEFORE m_PreloadTable

                // m_PreloadTable (2 items)
                bw.Write(2);
                bw.Write(0); bw.Write(1001L);
                bw.Write(1); bw.Write(2002L);

                // m_Container (1 item)
                bw.Write(1);
                WriteAlignedString(bw, ms, "assets/meshes/hero.prefab");
                bw.Write(0); // preloadIndex
                bw.Write(2); // preloadSize
                bw.Write(0); bw.Write(1001L); // asset PPtr

                // Extra map: m_HashContainer (1 item: UInt64 -> AssetInfo)
                bw.Write(1);
                bw.Write(0xCAFEBABE12345678UL);
                bw.Write(0);
                bw.Write(1);
                bw.Write(0); bw.Write(1001L);

                // m_MainAsset
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0L);

                // m_RuntimeCompatibility
                bw.Write(1u);
                // m_AssetBundleName
                WriteAlignedString(bw, ms, "bundle_characters");
                // m_Dependencies (1)
                bw.Write(1);
                WriteAlignedString(bw, ms, "bundle_common");
                // m_IsStreamedSceneAssetBundle + align
                bw.Write((byte)0);
                Align4(bw, ms);
                // m_ExplicitDataLayout
                bw.Write(2);
                // m_SceneHashes (1)
                bw.Write(1);
                WriteAlignedString(bw, ms, "scene_main");
                WriteAlignedString(bw, ms, "cab_abc123");
                // Extra map: m_GUIDPathMap (1: string -> string)
                bw.Write(1);
                WriteAlignedString(bw, ms, "0123456789abcdef0123456789abcdef");
                WriteAlignedString(bw, ms, "assets/meshes/hero.prefab");

                bw.Flush();
                payload = ms.ToArray();
            }

            byte[] fileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(142, AssetBundleCustomHash, tree)],
                objects: [(1L, 0, payload)]);

            var manager = new AssetsManager();
            try
            {
                var sf = LoadSerializedFileFromMemory(manager, "custom_ab.assets", fileBytes);
                var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
                var ab = new AssetBundle(objReader);

                Assert.Equal("custom_bundle_root", ab.m_Name);
                Assert.Equal(0x1234, ab.m_PathFlags);
                Assert.Equal(2, ab.m_PreloadTable.Length);
                Assert.Equal(1001L, ab.m_PreloadTable[0].m_PathID);
                Assert.Equal(2002L, ab.m_PreloadTable[1].m_PathID);
                Assert.Single(ab.m_Container);
                Assert.Equal("assets/meshes/hero.prefab", ab.m_Container[0].Key);
                Assert.Equal(2, ab.m_Container[0].Value.preloadSize);
                Assert.Equal(1001L, ab.m_Container[0].Value.asset.m_PathID);
                Assert.Equal("bundle_characters", ab.m_AssetBundleName);
                Assert.Single(ab.m_Dependencies);
                Assert.Equal("bundle_common", ab.m_Dependencies[0]);
                Assert.Single(ab.m_SceneHashes);
                Assert.Equal("cab_abc123", ab.m_SceneHashes[0].Value);
            }
            finally
            {
                manager.Clear();
            }
        }

        #endregion

        #region Mesh Custom Layout + Packed 10-10-10-2 Octahedral Normals

        [Fact]
        public void Mesh_PackedOctahedralNormals10_10_10_2_AccurateAcrossAllEightOctants()
        {
            var directions = new List<Vector3>();
            int[] signs = [-1, 1];
            foreach (int sx in signs)
            {
                foreach (int sy in signs)
                {
                    foreach (int sz in signs)
                    {
                        directions.Add(Normalize(new Vector3(sx * 0.35f, sy * 0.65f, sz * 0.67f)));
                        directions.Add(Normalize(new Vector3(sx * 0.85f, sy * 0.15f, sz * 0.50f)));
                        directions.Add(Normalize(new Vector3(sx * 0.12f, sy * 0.91f, sz * 0.39f)));
                    }
                }
            }
            // Cardinal axes & poles
            directions.Add(new Vector3(1, 0, 0));
            directions.Add(new Vector3(-1, 0, 0));
            directions.Add(new Vector3(0, 1, 0));
            directions.Add(new Vector3(0, -1, 0));
            directions.Add(new Vector3(0, 0, 1));
            directions.Add(new Vector3(0, 0, -1));

            var packed = new int[directions.Count];
            for (int i = 0; i < directions.Count; i++)
            {
                packed[i] = EncodePackedOctahedralNormal10_10_10_2(directions[i]);
            }

            var decoded = new float[directions.Count * 3];
            MeshHelper.DecodePackedOctahedralNormals10_10_10_2(packed, decoded);

            for (int i = 0; i < directions.Count; i++)
            {
                float nx = decoded[i * 3];
                float ny = decoded[i * 3 + 1];
                float nz = decoded[i * 3 + 2];
                Assert.False(float.IsNaN(nx) || float.IsNaN(ny) || float.IsNaN(nz));

                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                Assert.InRange(len, 1.0f - 1e-4f, 1.0f + 1e-4f);

                float dot = Math.Clamp(nx * directions[i].X + ny * directions[i].Y + nz * directions[i].Z, -1.0f, 1.0f);
                float angleDeg = MathF.Acos(dot) * (180.0f / MathF.PI);
                Assert.True(angleDeg < 0.25f, $"Direction {i} ({directions[i]}) decoded angle error {angleDeg:F4}° >= 0.25°.");
            }

            // Degenerate zero word must decode safely to a valid unit vector (0, 0, 1) with no NaN
            Span<float> zeroOut = stackalloc float[3];
            MeshHelper.DecodePackedOctahedralNormals10_10_10_2([0], zeroOut);
            Assert.InRange(MathF.Abs(zeroOut[2] - 1.0f), 0f, 1e-5f);
        }

        [Fact]
        public void Mesh_CustomCollisionFlagsExtraMetricsBonesPerVertexDeferredAndOctahedralNormals_ReadsCleanly()
        {
            var tree = BuildCustomMeshTypeTree();
            Assert.True(TypeTreeLayoutHelper.HasCustomMeshLayout(tree));

            // Use 2000 vertices (>= 16384 bytes for vertex buffer & >= 16384 bytes for 32-bit index buffer)
            // so we exercise BOTH deferred buffer preservation AND packed octahedral normal decoding!
            const int vertexCount = 2000;
            const int indexCount = 4500; // 1500 triangles, 4500 * 4 = 18000 bytes >= 16384
            var expectedNormals = new Vector3[vertexCount];
            byte[] vertexBytes = new byte[vertexCount * 16]; // 12B float3 pos + 4B packed 10-10-10-2 normal
            for (int v = 0; v < vertexCount; v++)
            {
                int off = v * 16;
                BinaryPrimitives.WriteSingleLittleEndian(vertexBytes.AsSpan(off, 4), v * 0.5f);
                BinaryPrimitives.WriteSingleLittleEndian(vertexBytes.AsSpan(off + 4, 4), -v * 0.25f);
                BinaryPrimitives.WriteSingleLittleEndian(vertexBytes.AsSpan(off + 8, 4), 1.0f);

                float theta = (v % 360) * (MathF.PI / 180.0f);
                float z = ((v % 200) / 100.0f) - 1.0f;
                float r = MathF.Sqrt(MathF.Max(0f, 1.0f - z * z));
                var n = Normalize(new Vector3(r * MathF.Cos(theta), r * MathF.Sin(theta), z));
                expectedNormals[v] = n;
                int packed = EncodePackedOctahedralNormal10_10_10_2(n);
                BinaryPrimitives.WriteInt32LittleEndian(vertexBytes.AsSpan(off + 12, 4), packed);
            }

            byte[] indexBytes = new byte[indexCount * 4];
            for (int t = 0; t < indexCount; t++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(indexBytes.AsSpan(t * 4, 4), (uint)(t % vertexCount));
            }

            byte[] meshPayload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(bw, ms, "CustomFork_HeroMesh");

                // m_SubMeshes (1)
                bw.Write(1);
                bw.Write(0u); // firstByte
                bw.Write((uint)indexCount); // indexCount
                bw.Write(0); // topology = Triangles
                bw.Write(0u); // baseVertex
                bw.Write(0u); // firstVertex
                bw.Write((uint)vertexCount); // vertexCount
                WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(1, 2, 3));

                // m_Shapes (empty)
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
                // m_BindPose, m_BoneNameHashes, m_RootBoneNameHash, m_BonesAABB, m_VariableBoneCountWeights
                bw.Write(0);
                bw.Write(0);
                bw.Write(0u);
                bw.Write(0);
                bw.Write(0);

                // Compression + readable + keep flags + 3 EXTRA collision bools (7 bytes total -> align4 to 8 bytes!)
                bw.Write((byte)0); // m_MeshCompression
                bw.Write((byte)1); // m_IsReadable
                bw.Write((byte)1); // m_KeepVertices
                bw.Write((byte)1); // m_KeepIndices
                bw.Write((byte)0); // m_CollisionMeshOnly (extra)
                bw.Write((byte)1); // m_CollisionMeshBaked (extra)
                bw.Write((byte)0); // m_CollisionMeshConvex (extra)
                Align4(bw, ms);

                // m_IndexFormat = 1 (32-bit UInt32 indices!)
                bw.Write(1);

                // m_IndexBuffer (vector<UInt8>)
                bw.Write(indexBytes.Length);
                bw.Write(indexBytes);
                Align4(bw, ms);

                // m_VertexData
                bw.Write((uint)vertexCount);
                // m_Channels (2 channels: ch0 pos float3, ch1 normal float1 packed 10-10-10-2)
                bw.Write(2);
                bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);  // pos
                bw.Write((byte)0); bw.Write((byte)12); bw.Write((byte)0); bw.Write((byte)1); // normal packed 10-10-10-2
                // m_DataSize (TypelessData)
                bw.Write(vertexBytes.Length);
                bw.Write(vertexBytes);
                Align4(bw, ms);

                // m_CompressedMesh (all empty)
                WriteEmptyCompressedMesh(bw, ms);
                // m_LocalAABB
                WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(5, 5, 5));
                // m_MeshUsageFlags
                bw.Write(0);
                // m_BakedConvexCollisionMesh (empty) + m_BakedTriangleCollisionMesh (16 dummy bytes skipped with 0 alloc)
                bw.Write(0);
                bw.Write(16);
                bw.Write(new byte[16]);
                // m_MeshMetrics[0..2] (3 floats — extra m_MeshMetrics[2]!)
                bw.Write(1.0f);
                bw.Write(2.0f);
                bw.Write(3.0f);
                // m_StreamData (empty inline)
                bw.Write(0UL);
                bw.Write(0u);
                WriteAlignedString(bw, ms, "");
                // Extra trailing field: m_BonesPerVertex
                bw.Write(4u);

                bw.Flush();
                meshPayload = ms.ToArray();
            }

            byte[] fileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(43, Enumerable.Range(0x61, 16).Select(i => (byte)i).ToArray(), tree)],
                objects: [(10L, 0, meshPayload)]);

            bool savedLazy = Mesh.LazyLoadMeshData;
            var manager = new AssetsManager();
            try
            {
                Mesh.LazyLoadMeshData = true;
                var sf = LoadSerializedFileFromMemory(manager, "custom_mesh.assets", fileBytes);
                var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
                var mesh = new Mesh(objReader);

                // Verify deferred inline buffers were NOT eagerly materialized during constructor!
                Assert.False(mesh.IsDataProcessed);
                Assert.Equal("CustomFork_HeroMesh", mesh.m_Name);
                Assert.Equal(vertexCount, mesh.m_VertexCount);
                Assert.Null(mesh.m_Vertices);
                Assert.Null(mesh.m_Normals);
                Assert.NotNull(mesh.m_VertexData);
                Assert.Empty(mesh.m_VertexData!.m_DataSize);

                // Now process lazily on demand
                mesh.EnsureProcessed();
                Assert.True(mesh.IsDataProcessed);
                Assert.Equal(indexCount, mesh.m_Indices.Count);
                Assert.Equal(vertexCount * 3, mesh.m_Vertices!.Length);
                Assert.Equal(vertexCount * 3, mesh.m_Normals!.Length);
                Assert.Equal(100 * 0.5f, mesh.m_Vertices[100 * 3]);

                // Verify every decoded octahedral normal is unit-length and within < 0.25°
                for (int v = 0; v < vertexCount; v += 17)
                {
                    float nx = mesh.m_Normals[v * 3];
                    float ny = mesh.m_Normals[v * 3 + 1];
                    float nz = mesh.m_Normals[v * 3 + 2];
                    float dot = Math.Clamp(nx * expectedNormals[v].X + ny * expectedNormals[v].Y + nz * expectedNormals[v].Z, -1f, 1f);
                    float angleDeg = MathF.Acos(dot) * (180.0f / MathF.PI);
                    Assert.True(angleDeg < 0.25f, $"Vertex {v} normal angle error {angleDeg:F4}° >= 0.25°.");
                }
            }
            finally
            {
                Mesh.LazyLoadMeshData = savedLazy;
                manager.Clear();
            }
        }

        [Fact]
        public void Mesh_ReadFromTypeTree_BindPoseMatchesBinaryReadBindPoses()
        {
            var tree = BuildCustomMeshTypeTree();
            Assert.True(TypeTreeLayoutHelper.HasCustomMeshLayout(tree));

            // Unity serializes Matrix4x4f in row-major order: e00, e01, e02, e03, e10, ...
            float[] pose0RowMajor =
            [
                1f, 0f, 0f, 0f,
                0f, 1f, 0f, 0f,
                0f, 0f, 1f, 0f,
                0f, 0f, 0f, 1f
            ];
            float[] pose1RowMajor =
            [
                0f, -1f, 0f, -1.25f,
                1f,  0f, 0f,  2.50f,
                0f,  0f, 1f, -3.75f,
                0f,  0f, 0f,  1.00f
            ];

            byte[] BuildMeshPayload(bool customFork)
            {
                const int vertexCount = 3;
                const int indexCount = 3;
                byte[] vertexBytes = new byte[vertexCount * 12];
                byte[] indexBytes = new byte[indexCount * 4];
                for (int t = 0; t < indexCount; t++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(indexBytes.AsSpan(t * 4, 4), (uint)t);
                }

                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

                WriteAlignedString(bw, ms, customFork ? "CustomFork_BindPoseMesh" : "Stock_BindPoseMesh");

                bw.Write(1);
                bw.Write(0u);
                bw.Write((uint)indexCount);
                bw.Write(0);
                bw.Write(0u);
                bw.Write(0u);
                bw.Write((uint)vertexCount);
                WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(1, 1, 1));

                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);

                bw.Write(2);
                foreach (float f in pose0RowMajor) bw.Write(f);
                foreach (float f in pose1RowMajor) bw.Write(f);

                bw.Write(2);
                bw.Write(0x11111111u);
                bw.Write(0x22222222u);
                bw.Write(0x11111111u);
                bw.Write(0);
                bw.Write(0);

                bw.Write((byte)0);
                bw.Write((byte)1);
                bw.Write((byte)1);
                bw.Write((byte)1);
                if (customFork)
                {
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                }
                Align4(bw, ms);

                bw.Write(1);
                bw.Write(indexBytes.Length);
                bw.Write(indexBytes);
                Align4(bw, ms);

                bw.Write((uint)vertexCount);
                bw.Write(1);
                bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);
                bw.Write(vertexBytes.Length);
                bw.Write(vertexBytes);
                Align4(bw, ms);

                WriteEmptyCompressedMesh(bw, ms);
                WriteAABB(bw, new Vector3(0, 0, 0), new Vector3(1, 1, 1));
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(1.0f);
                bw.Write(1.0f);
                if (customFork)
                {
                    bw.Write(1.0f);
                }
                bw.Write(0UL);
                bw.Write(0u);
                WriteAlignedString(bw, ms, "");
                if (customFork)
                {
                    bw.Write(4u);
                }

                bw.Flush();
                return ms.ToArray();
            }

            byte[] customFileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(43, Enumerable.Range(0x71, 16).Select(i => (byte)i).ToArray(), tree)],
                objects: [(10L, 0, BuildMeshPayload(customFork: true))]);

            byte[] stockFileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: false,
                types: [(43, Enumerable.Range(0x81, 16).Select(i => (byte)i).ToArray(), null)],
                objects: [(20L, 0, BuildMeshPayload(customFork: false))]);

            var manager = new AssetsManager();
            try
            {
                var customSf = LoadSerializedFileFromMemory(manager, "custom_bindpose.assets", customFileBytes);
                var customMesh = new Mesh(new ObjectReader(customSf.reader, customSf, customSf.m_Objects[0]));

                var stockSf = LoadSerializedFileFromMemory(manager, "stock_bindpose.assets", stockFileBytes);
                var stockMesh = new Mesh(new ObjectReader(stockSf.reader, stockSf, stockSf.m_Objects[0]));

                Assert.NotNull(customMesh.m_BindPose);
                Assert.NotNull(stockMesh.m_BindPose);
                Assert.Equal(2, customMesh.m_BindPose!.Length);
                Assert.Equal(2, stockMesh.m_BindPose!.Length);

                for (int p = 0; p < 2; p++)
                {
                    for (int r = 0; r < 4; r++)
                    {
                        for (int c = 0; c < 4; c++)
                        {
                            Assert.Equal(stockMesh.m_BindPose[p][r, c], customMesh.m_BindPose[p][r, c]);
                        }
                    }
                }

                var bp1 = customMesh.m_BindPose[1];
                Assert.Equal(-1.25f, bp1.M03);
                Assert.Equal(2.50f, bp1.M13);
                Assert.Equal(-3.75f, bp1.M23);
                Assert.Equal(0f, bp1.M30);
                Assert.Equal(0f, bp1.M31);
                Assert.Equal(0f, bp1.M32);
                Assert.Equal(-1f, bp1.M01);
                Assert.Equal(1f, bp1.M10);

                var rowNumerics = Mesh.BindPoseToRowVectorNumerics(bp1);
                Assert.Equal(new System.Numerics.Vector3(-1.25f, 2.50f, -3.75f), rowNumerics.Translation);
            }
            finally
            {
                manager.Clear();
            }
        }

        #endregion

        #region Shader Custom Layout

        [Fact]
        public void Shader_CustomKeywordsPassBoolsDescriptorParamsAndSubShaderBlobs_ParsesCleanly()
        {
            var tree = BuildCustomShaderTypeTree();
            Assert.True(TypeTreeLayoutHelper.HasCustomShaderLayout(tree));

            byte[] payload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(bw, ms, "CustomLitShader");

                // m_ParsedForm (SerializedShader)
                // m_PropInfo (0 props)
                bw.Write(0);
                // m_SubShaders (1 subshader)
                bw.Write(1);
                {
                    // m_Passes (1 pass)
                    bw.Write(1);
                    {
                        bw.Write(0); // m_EditorDataHash
                        bw.Write(0); // m_Platforms
                        bw.Write(1); // m_NameIndices (1)
                        WriteAlignedString(bw, ms, "_MainTex");
                        bw.Write(42);
                        bw.Write(0); // m_Type = Normal
                        // m_State (minimal SerializedShaderState)
                        WriteAlignedString(bw, ms, "ForwardLitState");
                        bw.Write((byte)0); // rtSeparateBlend
                        Align4(bw, ms);
                        bw.Write(0); // fogMode
                        bw.Write(0); // gpuProgramID
                        bw.Write(0); // m_Tags
                        bw.Write(200); // m_LOD
                        bw.Write((byte)1); // lighting
                        Align4(bw, ms);
                        bw.Write(3u); // m_ProgramMask
                        // progVertex (with m_CommonParameters having 1 sampler + 1 custom m_DescriptorSetParams!)
                        WriteMinimalCustomSerializedProgram(bw, ms, samplerId: 77u, bindPoint: 3, descriptorSetCount: 2);
                        // progFragment, progGeometry, progHull, progDomain, progRayTracing (empty)
                        WriteMinimalCustomSerializedProgram(bw, ms, samplerId: 0u, bindPoint: 0, descriptorSetCount: 0, includeSampler: false);
                        WriteMinimalCustomSerializedProgram(bw, ms, samplerId: 0u, bindPoint: 0, descriptorSetCount: 0, includeSampler: false);
                        WriteMinimalCustomSerializedProgram(bw, ms, samplerId: 0u, bindPoint: 0, descriptorSetCount: 0, includeSampler: false);
                        WriteMinimalCustomSerializedProgram(bw, ms, samplerId: 0u, bindPoint: 0, descriptorSetCount: 0, includeSampler: false);
                        WriteMinimalCustomSerializedProgram(bw, ms, samplerId: 0u, bindPoint: 0, descriptorSetCount: 0, includeSampler: false);
                        // m_HasInstancingVariant, m_HasProceduralInstancingVariant + 2 EXTRA pass bools!
                        bw.Write((byte)1);
                        bw.Write((byte)1);
                        bw.Write((byte)1); // m_ExtraPassFlagA
                        bw.Write((byte)0); // m_ExtraPassFlagB
                        Align4(bw, ms);
                        WriteAlignedString(bw, ms, "");
                        WriteAlignedString(bw, ms, "ForwardPass");
                        WriteAlignedString(bw, ms, "");
                        bw.Write(0); // m_Tags
                        bw.Write(0); // m_SerializedKeywordStateMask
                    }
                    bw.Write(0); // subshader m_Tags
                    bw.Write(300); // subshader m_LOD
                }
                // m_KeywordNames (2)
                bw.Write(2);
                WriteAlignedString(bw, ms, "_ALPHATEST_ON");
                WriteAlignedString(bw, ms, "_NORMALMAP");
                // Extra: m_DifferentMaterialCbKeywordNames (1)
                bw.Write(1);
                WriteAlignedString(bw, ms, "_CUSTOM_CB_SPLIT");
                // m_KeywordFlags (2 bytes + align)
                bw.Write(2);
                bw.Write((byte)1);
                bw.Write((byte)2);
                Align4(bw, ms);
                // m_Name, m_CustomEditorName, m_FallbackName
                WriteAlignedString(bw, ms, "Custom/PBR/CharacterLit");
                WriteAlignedString(bw, ms, "CustomShaderGUI");
                WriteAlignedString(bw, ms, "Diffuse");
                // m_Dependencies (0), m_CustomEditorForRenderPipelines (0)
                bw.Write(0);
                bw.Write(0);
                // m_DisableNoSubshadersMessage
                bw.Write((byte)0);
                Align4(bw, ms);

                // Top-level Shader program metadata
                // platforms (1: D3D11 = 4)
                bw.Write(1); bw.Write(4u);
                // offsets, compressedLengths, decompressedLengths (1x1 each)
                bw.Write(1); bw.Write(1); bw.Write(0u);
                bw.Write(1); bw.Write(1); bw.Write(4u);
                bw.Write(1); bw.Write(1); bw.Write(4u);
                // compressedBlob (4 bytes)
                bw.Write(4); bw.Write(new byte[] { 1, 2, 3, 4 });
                // stageCounts (1)
                bw.Write(1); bw.Write(2u);
                // EXTRA top-level fields: m_EnableShaderLODStreaming, subShaderBlobs (1 blob of 8 bytes), m_CompressionType
                bw.Write((byte)1);
                Align4(bw, ms);
                bw.Write(1); // subShaderBlobs count
                bw.Write(8); bw.Write(new byte[8]); // blob bytes
                bw.Write(2); // m_CompressionType

                // m_Dependencies (1)
                bw.Write(1);
                bw.Write(0); bw.Write(555L);
                // m_NonModifiableTextures (0)
                bw.Write(0);
                // m_ShaderIsBaked
                bw.Write((byte)1);
                Align4(bw, ms);

                bw.Flush();
                payload = ms.ToArray();
            }

            byte[] fileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(48, Enumerable.Range(0x71, 16).Select(i => (byte)i).ToArray(), tree)],
                objects: [(20L, 0, payload)]);

            var manager = new AssetsManager();
            try
            {
                var sf = LoadSerializedFileFromMemory(manager, "custom_shader.assets", fileBytes);

                var nameReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
                Assert.Equal("Custom/PBR/CharacterLit", Shader.ReadDisplayName(nameReader));

                var fullReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
                var shader = new Shader(fullReader);
                Assert.Equal("Custom/PBR/CharacterLit", shader.DisplayName);
                Assert.NotNull(shader.m_ParsedForm);
                Assert.Equal(["_ALPHATEST_ON", "_NORMALMAP"], shader.m_ParsedForm!.m_KeywordNames);
                Assert.Single(shader.m_ParsedForm.m_SubShaders);
                var pass = shader.m_ParsedForm.m_SubShaders[0].m_Passes[0];
                Assert.Equal("ForwardPass", pass.m_Name);
                Assert.True(pass.m_HasInstancingVariant);
                Assert.True(pass.m_HasProceduralInstancingVariant);
                Assert.NotNull(pass.progVertex.m_CommonParameters);
                Assert.Single(pass.progVertex.m_CommonParameters!.m_Samplers);
                Assert.Equal(77u, pass.progVertex.m_CommonParameters.m_Samplers[0].sampler);
                Assert.Equal(3, pass.progVertex.m_CommonParameters.m_Samplers[0].bindPoint);
                Assert.Single(shader.platforms);
                Assert.Equal(ShaderCompilerPlatform.D3D11, shader.platforms[0]);
                Assert.Equal([2u], shader.stageCounts);
                Assert.Single(shader.m_Dependencies);
                Assert.Equal(555L, shader.m_Dependencies[0].m_PathID);
                Assert.True(shader.m_ShaderIsBaked);
            }
            finally
            {
                manager.Clear();
            }
        }

        #endregion

        #region AnimationClip Quantized DenseClip & AnimatorController Custom Fields

        [Theory]
        [InlineData(4)]
        [InlineData(8)]
        [InlineData(12)]
        [InlineData(16)]
        public void QuantizedDenseClipDecoder_DecodesAllNibbleBitWidthsAccurately(int bitWidth)
        {
            const int frameCount = 2;
            const uint curveCount = 5; // 1 pos, 1 rot, 1 euler, 1 scale, 1 float
            float[] factors = [2.5f, 1.0f, 180.0f, 4.0f, 10.0f];
            float[] expected =
            [
                // Frame 0
                -2.5f, 1.0f, 0.0f, 4.0f, -10.0f,
                // Frame 1
                2.5f, -1.0f, 180.0f, -4.0f, 10.0f
            ];

            byte[] packed = EncodeQuantizedDenseSamples(expected, factors, bitWidth, frameCount, (int)curveCount);
            float[] decoded = QuantizedDenseClipDecoder.Decode(
                packed,
                bitWidth,
                frameCount,
                curveCount,
                positionCurveCount: 1,
                rotationCurveCount: 1,
                eulerCurveCount: 1,
                scaleCurveCount: 1,
                genericCurveCount: 0,
                positionFactor: factors[0],
                eulerFactor: factors[2],
                scaleFactor: factors[3],
                floatFactor: factors[4]);

            Assert.Equal(expected.Length, decoded.Length);
            double maxVal = (1UL << bitWidth) - 1UL;
            for (int i = 0; i < expected.Length; i++)
            {
                float factor = factors[i % (int)curveCount];
                double tol = (2.0 * factor / maxVal) + 1e-4;
                Assert.InRange(Math.Abs(decoded[i] - expected[i]), 0.0, tol);
            }
        }

        [Fact]
        public void AnimationClip_CustomFieldsAndQuantizedDenseClip_ParsesAndDecodesCleanly()
        {
            var tree = BuildCustomAnimationClipTypeTree();
            Assert.True(TypeTreeLayoutHelper.HasCustomAnimationClipLayout(tree));

            // 2 frames x 2 curves (1 pos with factor 5.0, 1 rot with factor 1.0), 8-bit quantized
            float[] expectedSamples = [-5.0f, 1.0f, 5.0f, -1.0f];
            byte[] aclBytes = [0x00, 0xFF, 0xFF, 0x00];

            byte[] payload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(bw, ms, "Hero_RunLoop");
                bw.Write((byte)0); // m_Legacy
                bw.Write((byte)0); // m_Compressed
                bw.Write((byte)1); // m_TransferCompressed (EXTRA)
                bw.Write((byte)1); // m_UseHighQualityCurve
                Align4(bw, ms);

                // 7 empty curve arrays
                for (int c = 0; c < 7; c++) bw.Write(0);

                bw.Write(30.0f); // m_SampleRate
                bw.Write(2);     // m_WrapMode
                bw.Write(8);     // m_aclType (EXTRA before m_Bounds)
                WriteAABB(bw, Vector3.Zero, new Vector3(1, 1, 1));

                // m_MuscleClipSize
                bw.Write(128u);
                // m_MuscleClip (minimal ClipMuscleConstant with quantized DenseClip)
                bw.Write(0.0f); // m_StartTime
                bw.Write(1.0f); // m_StopTime
                // m_Clip
                bw.Write(0); bw.Write(0u); // m_StreamedClip (empty)
                // m_DenseClip (quantized!)
                bw.Write(2);    // m_FrameCount
                bw.Write(2u);   // m_CurveCount
                bw.Write(30.0f);// m_SampleRate
                bw.Write(0.0f); // m_BeginTime
                bw.Write(0);    // m_SampleArray (empty — stored in m_ACLArray!)
                bw.Write(8);    // m_ACLType = 8-bit
                bw.Write(aclBytes.Length);
                bw.Write(aclBytes);
                Align4(bw, ms);
                bw.Write(5.0f); // m_PositionFactor
                bw.Write(1.0f); // m_EulerFactor
                bw.Write(1.0f); // m_ScaleFactor
                bw.Write(1.0f); // m_FloatFactor
                bw.Write(1u);   // m_nPositionCurves
                bw.Write(1u);   // m_nRotationCurves
                bw.Write(0u);   // m_nEulerCurves
                bw.Write(0u);   // m_nScaleCurves
                // m_ConstantClip (empty)
                bw.Write(0);
                // m_LoopTime + align
                bw.Write((byte)1);
                Align4(bw, ms);

                // m_ClipBindingConstant (1 GenericBinding, 0 pptrCurveMapping)
                bw.Write(1);
                bw.Write(0xAABBCCDDu); // path
                bw.Write(1u);          // attribute = Position
                bw.Write(0); bw.Write(0L); // script PPtr
                bw.Write((int)ClassIDType.Transform); // typeID
                bw.Write((byte)0); // customType
                bw.Write((byte)0); // isPPtrCurve
                Align4(bw, ms);
                bw.Write(0); // pptrCurveMapping

                // EXTRA: AnimClipAclCompressedBuffer m_AclCompressedBuffer (12 opaque bytes)
                bw.Write(12);
                bw.Write(new byte[12]);

                bw.Write((byte)1); // m_HasGenericRootTransform
                bw.Write((byte)0); // m_HasMotionFloatCurves
                Align4(bw, ms);

                // m_Events (1 event)
                bw.Write(1);
                bw.Write(0.5f);
                WriteAlignedString(bw, ms, "OnFootstep");
                WriteAlignedString(bw, ms, "Left");
                bw.Write(0); bw.Write(0L);
                bw.Write(1.5f);
                bw.Write(2);
                bw.Write(0);

                // Trailing extra fields: m_ClipTag, m_TotalSize
                bw.Write(99);
                bw.Write(4096);

                bw.Flush();
                payload = ms.ToArray();
            }

            byte[] fileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(74, Enumerable.Range(0x81, 16).Select(i => (byte)i).ToArray(), tree)],
                objects: [(30L, 0, payload)]);

            var manager = new AssetsManager();
            try
            {
                var sf = LoadSerializedFileFromMemory(manager, "custom_anim.assets", fileBytes);
                var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
                var clip = new AnimationClip(objReader);

                Assert.Equal("Hero_RunLoop", clip.m_Name);
                Assert.Equal(30.0f, clip.m_SampleRate);
                Assert.NotNull(clip.m_MuscleClip?.m_Clip?.m_DenseClip);
                Assert.Equal(expectedSamples.Length, clip.m_MuscleClip!.m_Clip.m_DenseClip.m_SampleArray.Length);
                for (int i = 0; i < expectedSamples.Length; i++)
                {
                    Assert.InRange(Math.Abs(clip.m_MuscleClip.m_Clip.m_DenseClip.m_SampleArray[i] - expectedSamples[i]), 0f, 1e-4f);
                }
                Assert.NotNull(clip.m_ClipBindingConstant);
                Assert.Single(clip.m_ClipBindingConstant!.genericBindings);
                Assert.Equal(0xAABBCCDDu, clip.m_ClipBindingConstant.genericBindings[0].path);
                Assert.Single(clip.m_Events);
                Assert.Equal("OnFootstep", clip.m_Events[0].functionName);

                // Also verify SemanticLightweightObjectFactory reads custom AnimationClip without throwing!
                var lightReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
                Assert.True(SemanticLightweightObjectFactory.TryReadLightweightAnimationClip(lightReader, out var lightClip));
                Assert.NotNull(lightClip);
                Assert.Equal("Hero_RunLoop", lightClip!.m_Name);
                Assert.Single(lightClip.m_ClipBindingConstant!.genericBindings);
                Assert.Equal(0xAABBCCDDu, lightClip.m_ClipBindingConstant.genericBindings[0].path);
            }
            finally
            {
                manager.Clear();
            }
        }

        [Fact]
        public void AnimatorController_CustomTOSDataAndExtraFields_ParsesCleanly()
        {
            var tree = BuildCustomAnimatorControllerTypeTree();
            Assert.True(TypeTreeLayoutHelper.HasCustomAnimatorControllerLayout(tree));

            byte[] payload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                WriteAlignedString(bw, ms, "Hero_Controller");
                bw.Write(64u); // m_ControllerSize

                // m_Controller (ControllerConstant with extra m_ClothCalculatorType)
                // m_LayerArray (1 layer with extra field m_CustomLayerTag)
                bw.Write(1);
                bw.Write(0u); // m_StateMachineIndex
                bw.Write(0u); // m_StateMachineMotionSetIndex
                bw.Write(0u); bw.Write(0u); bw.Write(0u); // m_BodyMask
                bw.Write(0); // m_SkeletonMask.m_Data
                bw.Write(0u); // m_Binding
                bw.Write(0); // m_LayerBlendingMode
                bw.Write(1.0f); // m_DefaultWeight
                bw.Write((byte)1); // m_IKPass
                bw.Write((byte)0); // m_SyncedLayerAffectsTiming
                Align4(bw, ms);
                bw.Write(777); // EXTRA: m_CustomLayerTag

                // m_StateMachineArray (1 empty state machine)
                bw.Write(1);
                bw.Write(0); // m_StateConstantArray
                bw.Write(0); // m_AnyStateTransitionConstantArray
                bw.Write(0); // m_SelectorStateConstantArray
                bw.Write(42u); // m_DefaultState
                bw.Write(1u);  // m_MotionSetCount

                // m_Values (empty), m_DefaultValues (empty)
                bw.Write(0);
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
                // EXTRA inside ControllerConstant: m_ClothCalculatorType
                bw.Write(3);

                // Renamed m_TOSData (map<UInt32, string>) with 2 entries!
                bw.Write(2);
                bw.Write(0x11111111u); WriteAlignedString(bw, ms, "Base Layer");
                bw.Write(0x22222222u); WriteAlignedString(bw, ms, "Idle");

                // m_AnimationClips (2)
                bw.Write(2);
                bw.Write(0); bw.Write(901L);
                bw.Write(0); bw.Write(902L);

                // m_StateMachineBehaviourVectorDescription (empty)
                bw.Write(0); bw.Write(0);
                // m_StateMachineBehaviours (0)
                bw.Write(0);
                // m_MultiThreadedStateMachine
                bw.Write((byte)1);
                Align4(bw, ms);
                // Trailing custom root fields: m_ClothCalculatorType, m_EnableOptClipBindings, m_ReserveCount
                bw.Write(5);
                bw.Write((byte)1);
                Align4(bw, ms);
                bw.Write(16);

                bw.Flush();
                payload = ms.ToArray();
            }

            byte[] fileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(91, Enumerable.Range(0x91, 16).Select(i => (byte)i).ToArray(), tree)],
                objects: [(40L, 0, payload)]);

            var manager = new AssetsManager();
            try
            {
                var sf = LoadSerializedFileFromMemory(manager, "custom_animctrl.assets", fileBytes);
                var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
                var ctrl = new AnimatorController(objReader);

                Assert.Equal("Hero_Controller", ctrl.m_Name);
                Assert.Single(ctrl.m_Controller.m_LayerArray);
                Assert.True(ctrl.m_Controller.m_LayerArray[0].m_IKPass);
                Assert.Single(ctrl.m_Controller.m_StateMachineArray);
                Assert.Equal(42u, ctrl.m_Controller.m_StateMachineArray[0].m_DefaultState);
                Assert.Equal(2, ctrl.m_TOS.Length);
                Assert.Equal("Base Layer", ctrl.m_TOS[0].Value);
                Assert.Equal("Idle", ctrl.m_TOS[1].Value);
                Assert.Equal(2, ctrl.m_AnimationClips.Length);
                Assert.Equal(901L, ctrl.m_AnimationClips[0].m_PathID);
                Assert.Equal(902L, ctrl.m_AnimationClips[1].m_PathID);
                Assert.True(ctrl.m_MultiThreadedStateMachine);
            }
            finally
            {
                manager.Clear();
            }
        }

        #endregion

        #region SemanticLightweightObjectFactory Custom SkinnedMeshRenderer

        [Fact]
        public void SemanticLightweightObjectFactory_CustomSkinnedMeshRenderer_ReadsWithoutThrowing()
        {
            var tree = BuildCustomSkinnedMeshRendererTypeTree();
            Assert.True(TypeTreeLayoutHelper.HasCustomRendererLayout(tree, isSkinnedMeshRenderer: true));

            byte[] payload;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                // m_GameObject
                bw.Write(0); bw.Write(500L);
                // m_Enabled + EXTRA m_RealtimeShadowCaster (2 bytes + align4)
                bw.Write((byte)1);
                bw.Write((byte)1);
                Align4(bw, ms);
                // EXTRA m_SubMeshRenderMode, m_CharacterIndex before m_Materials!
                bw.Write(3);
                bw.Write(7);
                // m_Materials (2)
                bw.Write(2);
                bw.Write(0); bw.Write(601L);
                bw.Write(0); bw.Write(602L);
                // EXTRA m_SkinningRoot PPtr before m_Mesh
                bw.Write(0); bw.Write(700L);
                // m_Quality, m_UpdateWhenOffscreen
                bw.Write(4);
                bw.Write((byte)1);
                Align4(bw, ms);
                // m_Mesh
                bw.Write(0); bw.Write(800L);
                // m_Bones (3)
                bw.Write(3);
                bw.Write(0); bw.Write(811L);
                bw.Write(0); bw.Write(812L);
                bw.Write(0); bw.Write(813L);
                // m_BlendShapeWeights (4 floats skipped)
                bw.Write(4);
                bw.Write(0.1f); bw.Write(0.2f); bw.Write(0.3f); bw.Write(0.4f);
                // m_RootBone
                bw.Write(0); bw.Write(810L);
                // m_AABB + m_DirtyAABB
                WriteAABB(bw, Vector3.Zero, Vector3.One);
                bw.Write((byte)0);
                Align4(bw, ms);

                bw.Flush();
                payload = ms.ToArray();
            }

            byte[] fileBytes = BuildSerializedFileV22(
                "2021.3.34f5",
                enableTypeTree: true,
                types: [(137, Enumerable.Range(0xA1, 16).Select(i => (byte)i).ToArray(), tree)],
                objects: [(50L, 0, payload)]);

            var manager = new AssetsManager();
            try
            {
                var sf = LoadSerializedFileFromMemory(manager, "custom_smr.assets", fileBytes);
                var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);

                Assert.True(SemanticLightweightObjectFactory.TryReadLightweightSkinnedMeshRenderer(objReader, out var smr));
                Assert.NotNull(smr);
                Assert.Equal(500L, smr!.m_GameObject.m_PathID);
                Assert.Equal(2, smr.m_Materials.Length);
                Assert.Equal(601L, smr.m_Materials[0].m_PathID);
                Assert.Equal(602L, smr.m_Materials[1].m_PathID);
                Assert.Equal(800L, smr.m_Mesh.m_PathID);
                Assert.Equal(3, smr.m_Bones.Length);
                Assert.Equal(811L, smr.m_Bones[0].m_PathID);
                Assert.Equal(813L, smr.m_Bones[2].m_PathID);
                Assert.NotNull(smr.m_RootBone);
                Assert.Equal(810L, smr.m_RootBone!.m_PathID);
            }
            finally
            {
                manager.Clear();
            }
        }

        #endregion

        #region Synthetic Builders & Helpers

        private static Vector3 Normalize(Vector3 v)
        {
            float len = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
            return new Vector3(v.X / len, v.Y / len, v.Z / len);
        }

        private static int EncodePackedOctahedralNormal10_10_10_2(Vector3 n)
        {
            float invL1 = 1.0f / (MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z));
            float ox = n.X * invL1;
            float oy = n.Y * invL1;
            if (n.Z < 0.0f)
            {
                float fx = (1.0f - MathF.Abs(oy)) * (ox >= 0.0f ? 1.0f : -1.0f);
                float fy = (1.0f - MathF.Abs(ox)) * (oy >= 0.0f ? 1.0f : -1.0f);
                ox = fx;
                oy = fy;
            }

            int sx = Math.Clamp((int)MathF.Round(ox * 511.0f), -511, 511);
            int sy = Math.Clamp((int)MathF.Round(oy * 511.0f), -511, 511);
            return (sx & 0x3FF) | ((sy & 0x3FF) << 10);
        }

        private static byte[] EncodeQuantizedDenseSamples(float[] samples, float[] factors, int bitWidth, int frameCount, int curveCount)
        {
            int nibblesPerSample = bitWidth >> 2;
            var nibbles = new List<byte>(samples.Length * nibblesPerSample);
            double maxVal = (1UL << bitWidth) - 1UL;

            for (int f = 0; f < frameCount; f++)
            {
                for (int c = 0; c < curveCount; c++)
                {
                    float val = samples[f * curveCount + c];
                    float factor = factors[c];
                    double norm = Math.Clamp((val / factor) * 0.5 + 0.5, 0.0, 1.0);
                    ulong raw = (ulong)Math.Round(norm * maxVal);

                    int byteIdx = 0;
                    int rem = nibblesPerSample;
                    while (rem >= 2)
                    {
                        byte b = (byte)((raw >> (byteIdx * 8)) & 0xFF);
                        nibbles.Add((byte)(b >> 4));
                        nibbles.Add((byte)(b & 0x0F));
                        byteIdx++;
                        rem -= 2;
                    }
                    if (rem == 1)
                    {
                        nibbles.Add((byte)((raw >> (byteIdx * 8)) & 0x0F));
                    }
                }
            }

            var packed = new byte[(nibbles.Count + 1) / 2];
            for (int i = 0; i < nibbles.Count; i++)
            {
                if ((i & 1) == 0)
                    packed[i >> 1] = (byte)(nibbles[i] << 4);
                else
                    packed[i >> 1] |= nibbles[i];
            }
            return packed;
        }

        private static SerializedFile LoadSerializedFileFromMemory(AssetsManager manager, string name, byte[] bytes)
        {
            var ms = new MemoryStream(bytes, writable: false);
            var reader = new FileReader(name, ms);
            var sf = new SerializedFile(reader, manager);
            manager.assetsFileList.Add(sf);
            return sf;
        }

        private static byte[] BuildCustomTexture2DPayload(string name, int width, int height, int textureGroup, int filterMode, string streamPath)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, ms, name);
            bw.Write(width);
            bw.Write(height);
            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1); // m_MipCount
            bw.Write((byte)0); // m_IsReadable
            Align4(bw, ms);
            // GLTextureSettings with extra int m_TextureGroup!
            bw.Write(filterMode); // m_FilterMode
            bw.Write(1); // m_Aniso
            bw.Write(0.0f); // m_MipBias
            bw.Write(0); // m_WrapU
            bw.Write(0); // m_WrapV
            bw.Write(0); // m_WrapW
            bw.Write(textureGroup); // EXTRA field!
            // image data (empty)
            bw.Write(0);
            // m_StreamData (non-empty streamed resource so Texture2D.TryReadFromTypeTree accepts it cleanly)
            bw.Write(0UL);
            bw.Write(string.IsNullOrEmpty(streamPath) ? 0u : 4096u);
            WriteAlignedString(bw, ms, streamPath);
            bw.Flush();
            return ms.ToArray();
        }

        private static TypeTree BuildCustomTexture2DTypeTree()
        {
            var b = new TypeTreeBuilder();
            b.Add(0, "Texture2D", "Base", -1);
            b.AddString(1, "m_Name");
            b.Add(1, "int", "m_Width", 4);
            b.Add(1, "int", "m_Height", 4);
            b.Add(1, "int", "m_TextureFormat", 4);
            b.Add(1, "int", "m_MipCount", 4);
            b.Add(1, "bool", "m_IsReadable", 1, align: true);
            b.Add(1, "GLTextureSettings", "m_TextureSettings", 28);
            b.Add(2, "int", "m_FilterMode", 4);
            b.Add(2, "int", "m_Aniso", 4);
            b.Add(2, "float", "m_MipBias", 4);
            b.Add(2, "int", "m_WrapU", 4);
            b.Add(2, "int", "m_WrapV", 4);
            b.Add(2, "int", "m_WrapW", 4);
            b.Add(2, "int", "m_TextureGroup", 4);
            b.AddTypelessData(1, "image data", align: true);
            b.AddStreamingInfo(1, "m_StreamData");
            return b.Build();
        }

        private static TypeTree BuildCustomAssetBundleTypeTree()
        {
            var b = new TypeTreeBuilder();
            b.Add(0, "AssetBundle", "Base", -1);
            b.AddString(1, "m_Name");
            b.Add(1, "int", "m_PathFlags", 4); // Moved BEFORE m_PreloadTable!
            b.AddVector(1, "m_PreloadTable", lvl => b.AddPPtr(lvl, "PPtr<Object>", "data"));
            b.AddMap(1, "m_Container",
                lvl => b.AddString(lvl, "first"),
                lvl => b.AddAssetInfo(lvl, "second"));
            b.AddMap(1, "m_HashContainer",
                lvl => b.Add(lvl, "UInt64", "first", 8),
                lvl => b.AddAssetInfo(lvl, "second"));
            b.AddAssetInfo(1, "m_MainAsset");
            b.Add(1, "unsigned int", "m_RuntimeCompatibility", 4);
            b.AddString(1, "m_AssetBundleName");
            b.AddVector(1, "m_Dependencies", lvl => b.AddString(lvl, "data"));
            b.Add(1, "bool", "m_IsStreamedSceneAssetBundle", 1, align: true);
            b.Add(1, "int", "m_ExplicitDataLayout", 4);
            b.AddMap(1, "m_SceneHashes",
                lvl => b.AddString(lvl, "first"),
                lvl => b.AddString(lvl, "second"));
            b.AddMap(1, "m_GUIDPathMap",
                lvl => b.AddString(lvl, "first"),
                lvl => b.AddString(lvl, "second"));
            return b.Build();
        }

        private static TypeTree BuildCustomMeshTypeTree()
        {
            var b = new TypeTreeBuilder();
            b.Add(0, "Mesh", "Base", -1);
            b.AddString(1, "m_Name");
            b.AddVector(1, "m_SubMeshes", lvl =>
            {
                b.Add(lvl, "SubMesh", "data", 48);
                b.Add(lvl + 1, "unsigned int", "firstByte", 4);
                b.Add(lvl + 1, "unsigned int", "indexCount", 4);
                b.Add(lvl + 1, "int", "topology", 4);
                b.Add(lvl + 1, "unsigned int", "baseVertex", 4);
                b.Add(lvl + 1, "unsigned int", "firstVertex", 4);
                b.Add(lvl + 1, "unsigned int", "vertexCount", 4);
                b.AddAABB(lvl + 1, "localAABB");
            });
            b.Add(1, "BlendShapeData", "m_Shapes", -1);
            b.AddVector(2, "vertices", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(2, "shapes", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(2, "channels", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(2, "fullWeights", lvl => b.Add(lvl, "float", "data", 4));
            b.AddVector(1, "m_BindPose", lvl => b.AddMatrix4x4(lvl, "data"));
            b.AddVector(1, "m_BoneNameHashes", lvl => b.Add(lvl, "unsigned int", "data", 4));
            b.Add(1, "unsigned int", "m_RootBoneNameHash", 4);
            b.AddVector(1, "m_BonesAABB", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(1, "m_VariableBoneCountWeights", lvl => b.Add(lvl, "unsigned int", "data", 4));
            b.Add(1, "UInt8", "m_MeshCompression", 1);
            b.Add(1, "bool", "m_IsReadable", 1);
            b.Add(1, "bool", "m_KeepVertices", 1);
            b.Add(1, "bool", "m_KeepIndices", 1);
            b.Add(1, "bool", "m_CollisionMeshOnly", 1);
            b.Add(1, "bool", "m_CollisionMeshBaked", 1);
            b.Add(1, "bool", "m_CollisionMeshConvex", 1, align: true);
            b.Add(1, "int", "m_IndexFormat", 4);
            b.AddVector(1, "m_IndexBuffer", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
            b.Add(1, "VertexData", "m_VertexData", -1, align: true);
            b.Add(2, "unsigned int", "m_VertexCount", 4);
            b.AddVector(2, "m_Channels", lvl =>
            {
                b.Add(lvl, "ChannelInfo", "data", 4);
                b.Add(lvl + 1, "UInt8", "stream", 1);
                b.Add(lvl + 1, "UInt8", "offset", 1);
                b.Add(lvl + 1, "UInt8", "format", 1);
                b.Add(lvl + 1, "UInt8", "dimension", 1);
            });
            b.AddTypelessData(2, "m_DataSize", align: true);
            b.AddCompressedMesh(1, "m_CompressedMesh");
            b.AddAABB(1, "m_LocalAABB");
            b.Add(1, "int", "m_MeshUsageFlags", 4);
            b.AddVector(1, "m_BakedConvexCollisionMesh", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
            b.AddVector(1, "m_BakedTriangleCollisionMesh", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
            b.Add(1, "float", "m_MeshMetrics[0]", 4);
            b.Add(1, "float", "m_MeshMetrics[1]", 4);
            b.Add(1, "float", "m_MeshMetrics[2]", 4); // EXTRA metric!
            b.AddStreamingInfo(1, "m_StreamData");
            b.Add(1, "unsigned int", "m_BonesPerVertex", 4); // EXTRA trailing field!
            return b.Build();
        }

        private static TypeTree BuildCustomShaderTypeTree()
        {
            var b = new TypeTreeBuilder();
            b.Add(0, "Shader", "Base", -1);
            b.AddString(1, "m_Name");
            b.Add(1, "SerializedShader", "m_ParsedForm", -1);
            b.Add(2, "SerializedProperties", "m_PropInfo", -1);
            b.AddVector(3, "m_Props", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(2, "m_SubShaders", lvl =>
            {
                b.Add(lvl, "SerializedSubShader", "data", -1);
                b.AddVector(lvl + 1, "m_Passes", pl =>
                {
                    b.Add(pl, "SerializedPass", "data", -1);
                    b.AddVector(pl + 1, "m_EditorDataHash", hl => b.AddHash128(hl, "data"));
                    b.AddVector(pl + 1, "m_Platforms", ul => b.Add(ul, "UInt8", "data", 1), alignArray: true);
                    b.AddMap(pl + 1, "m_NameIndices",
                        kl => b.AddString(kl, "first"),
                        vl => b.Add(vl, "int", "second", 4));
                    b.Add(pl + 1, "int", "m_Type", 4);
                    b.Add(pl + 1, "SerializedShaderState", "m_State", -1);
                    b.AddString(pl + 2, "m_Name");
                    b.Add(pl + 2, "bool", "rtSeparateBlend", 1, align: true);
                    b.Add(pl + 2, "int", "fogMode", 4);
                    b.Add(pl + 2, "int", "gpuProgramID", 4);
                    b.Add(pl + 2, "SerializedTagMap", "m_Tags", -1);
                    b.AddMap(pl + 3, "tags", kl => b.AddString(kl, "first"), vl => b.AddString(vl, "second"));
                    b.Add(pl + 2, "int", "m_LOD", 4);
                    b.Add(pl + 2, "bool", "lighting", 1, align: true);
                    b.Add(pl + 1, "unsigned int", "m_ProgramMask", 4);
                    AddCustomSerializedProgramNodes(b, pl + 1, "progVertex");
                    AddCustomSerializedProgramNodes(b, pl + 1, "progFragment");
                    AddCustomSerializedProgramNodes(b, pl + 1, "progGeometry");
                    AddCustomSerializedProgramNodes(b, pl + 1, "progHull");
                    AddCustomSerializedProgramNodes(b, pl + 1, "progDomain");
                    AddCustomSerializedProgramNodes(b, pl + 1, "progRayTracing");
                    b.Add(pl + 1, "bool", "m_HasInstancingVariant", 1);
                    b.Add(pl + 1, "bool", "m_HasProceduralInstancingVariant", 1);
                    b.Add(pl + 1, "bool", "m_ExtraPassFlagA", 1); // EXTRA pass bool #1
                    b.Add(pl + 1, "bool", "m_ExtraPassFlagB", 1, align: true); // EXTRA pass bool #2
                    b.AddString(pl + 1, "m_UseName");
                    b.AddString(pl + 1, "m_Name");
                    b.AddString(pl + 1, "m_TextureName");
                    b.Add(pl + 1, "SerializedTagMap", "m_Tags", -1);
                    b.AddMap(pl + 2, "tags", kl => b.AddString(kl, "first"), vl => b.AddString(vl, "second"));
                    b.AddVector(pl + 1, "m_SerializedKeywordStateMask", ul => b.Add(ul, "UInt16", "data", 2), alignArray: true);
                });
                b.Add(lvl + 1, "SerializedTagMap", "m_Tags", -1);
                b.AddMap(lvl + 2, "tags", kl => b.AddString(kl, "first"), vl => b.AddString(vl, "second"));
                b.Add(lvl + 1, "int", "m_LOD", 4);
            });
            b.AddVector(2, "m_KeywordNames", lvl => b.AddString(lvl, "data"));
            b.AddVector(2, "m_DifferentMaterialCbKeywordNames", lvl => b.AddString(lvl, "data")); // EXTRA!
            b.AddVector(2, "m_KeywordFlags", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
            b.AddString(2, "m_Name");
            b.AddString(2, "m_CustomEditorName");
            b.AddString(2, "m_FallbackName");
            b.AddVector(2, "m_Dependencies", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(2, "m_CustomEditorForRenderPipelines", lvl => b.Add(lvl, "int", "data", 4));
            b.Add(2, "bool", "m_DisableNoSubshadersMessage", 1, align: true);

            b.AddVector(1, "platforms", lvl => b.Add(lvl, "unsigned int", "data", 4));
            b.AddVector(1, "offsets", lvl => b.AddVector(lvl, "data", il => b.Add(il, "unsigned int", "data", 4)));
            b.AddVector(1, "compressedLengths", lvl => b.AddVector(lvl, "data", il => b.Add(il, "unsigned int", "data", 4)));
            b.AddVector(1, "decompressedLengths", lvl => b.AddVector(lvl, "data", il => b.Add(il, "unsigned int", "data", 4)));
            b.AddVector(1, "compressedBlob", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
            b.AddVector(1, "stageCounts", lvl => b.Add(lvl, "unsigned int", "data", 4));
            b.Add(1, "bool", "m_EnableShaderLODStreaming", 1, align: true); // EXTRA!
            b.AddVector(1, "subShaderBlobs", lvl => b.AddVector(lvl, "data", il => b.Add(il, "UInt8", "data", 1), alignArray: true)); // EXTRA!
            b.Add(1, "int", "m_CompressionType", 4); // EXTRA!
            b.AddVector(1, "m_Dependencies", lvl => b.AddPPtr(lvl, "PPtr<Shader>", "data"));
            b.AddMap(1, "m_NonModifiableTextures",
                lvl => b.AddString(lvl, "first"),
                lvl => b.AddPPtr(lvl, "PPtr<Texture>", "second"));
            b.Add(1, "bool", "m_ShaderIsBaked", 1, align: true);
            return b.Build();
        }

        private static void AddCustomSerializedProgramNodes(TypeTreeBuilder b, int level, string name)
        {
            b.Add(level, "SerializedProgram", name, -1);
            b.AddVector(level + 1, "m_SubPrograms", lvl => b.Add(lvl, "int", "data", 4));
            b.Add(level + 1, "SerializedProgramParameters", "m_CommonParameters", -1);
            b.AddVector(level + 2, "m_Samplers", lvl =>
            {
                b.Add(lvl, "SamplerParameter", "data", 8);
                b.Add(lvl + 1, "unsigned int", "sampler", 4);
                b.Add(lvl + 1, "int", "bindPoint", 4);
            });
            // EXTRA: m_DescriptorSetParams
            b.AddVector(level + 2, "m_DescriptorSetParams", lvl => b.Add(lvl, "int", "data", 4));
        }

        private static void WriteMinimalCustomSerializedProgram(BinaryWriter bw, MemoryStream ms, uint samplerId, int bindPoint, int descriptorSetCount, bool includeSampler = true)
        {
            _ = ms;
            bw.Write(0); // m_SubPrograms
            if (includeSampler)
            {
                bw.Write(1); // m_Samplers count
                bw.Write(samplerId);
                bw.Write(bindPoint);
            }
            else
            {
                bw.Write(0);
            }
            bw.Write(descriptorSetCount);
            for (int i = 0; i < descriptorSetCount; i++)
            {
                bw.Write(100 + i);
            }
        }

        private static TypeTree BuildCustomAnimationClipTypeTree()
        {
            var b = new TypeTreeBuilder();
            b.Add(0, "AnimationClip", "Base", -1);
            b.AddString(1, "m_Name");
            b.Add(1, "bool", "m_Legacy", 1);
            b.Add(1, "bool", "m_Compressed", 1);
            b.Add(1, "bool", "m_TransferCompressed", 1); // EXTRA
            b.Add(1, "bool", "m_UseHighQualityCurve", 1, align: true);
            b.AddVector(1, "m_RotationCurves", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(1, "m_CompressedRotationCurves", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(1, "m_EulerCurves", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(1, "m_PositionCurves", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(1, "m_ScaleCurves", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(1, "m_FloatCurves", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(1, "m_PPtrCurves", lvl => b.Add(lvl, "int", "data", 4));
            b.Add(1, "float", "m_SampleRate", 4);
            b.Add(1, "int", "m_WrapMode", 4);
            b.Add(1, "int", "m_aclType", 4); // EXTRA before m_Bounds
            b.AddAABB(1, "m_Bounds");
            b.Add(1, "unsigned int", "m_MuscleClipSize", 4);
            b.Add(1, "ClipMuscleConstant", "m_MuscleClip", -1);
            b.Add(2, "float", "m_StartTime", 4);
            b.Add(2, "float", "m_StopTime", 4);
            b.Add(2, "OffsetPtr", "m_Clip", -1);
            b.Add(3, "Clip", "data", -1);
            b.Add(4, "StreamedClip", "m_StreamedClip", -1);
            b.AddVector(5, "data", lvl => b.Add(lvl, "unsigned int", "data", 4));
            b.Add(5, "unsigned int", "curveCount", 4);
            b.Add(4, "DenseClip", "m_DenseClip", -1);
            b.Add(5, "int", "m_FrameCount", 4);
            b.Add(5, "unsigned int", "m_CurveCount", 4);
            b.Add(5, "float", "m_SampleRate", 4);
            b.Add(5, "float", "m_BeginTime", 4);
            b.AddVector(5, "m_SampleArray", lvl => b.Add(lvl, "float", "data", 4));
            b.Add(5, "int", "m_ACLType", 4);
            b.AddVector(5, "m_ACLArray", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
            b.Add(5, "float", "m_PositionFactor", 4);
            b.Add(5, "float", "m_EulerFactor", 4);
            b.Add(5, "float", "m_ScaleFactor", 4);
            b.Add(5, "float", "m_FloatFactor", 4);
            b.Add(5, "unsigned int", "m_nPositionCurves", 4);
            b.Add(5, "unsigned int", "m_nRotationCurves", 4);
            b.Add(5, "unsigned int", "m_nEulerCurves", 4);
            b.Add(5, "unsigned int", "m_nScaleCurves", 4);
            b.Add(4, "ConstantClip", "m_ConstantClip", -1);
            b.AddVector(5, "data", lvl => b.Add(lvl, "float", "data", 4));
            b.Add(2, "bool", "m_LoopTime", 1, align: true);
            b.Add(1, "AnimationClipBindingConstant", "m_ClipBindingConstant", -1);
            b.AddVector(2, "genericBindings", lvl =>
            {
                b.Add(lvl, "GenericBinding", "data", 28);
                b.Add(lvl + 1, "unsigned int", "path", 4);
                b.Add(lvl + 1, "unsigned int", "attribute", 4);
                b.AddPPtr(lvl + 1, "PPtr<Object>", "script");
                b.Add(lvl + 1, "int", "typeID", 4);
                b.Add(lvl + 1, "UInt8", "customType", 1);
                b.Add(lvl + 1, "UInt8", "isPPtrCurve", 1, align: true);
            });
            b.AddVector(2, "pptrCurveMapping", lvl => b.AddPPtr(lvl, "PPtr<Object>", "data"));
            // EXTRA: AnimClipAclCompressedBuffer
            b.Add(1, "AnimClipAclCompressedBuffer", "m_AclCompressedBuffer", -1);
            b.AddVector(2, "m_Data", lvl => b.Add(lvl, "UInt8", "data", 1), alignArray: true);
            b.Add(1, "bool", "m_HasGenericRootTransform", 1);
            b.Add(1, "bool", "m_HasMotionFloatCurves", 1, align: true);
            b.AddVector(1, "m_Events", lvl =>
            {
                b.Add(lvl, "AnimationEvent", "data", -1);
                b.Add(lvl + 1, "float", "time", 4);
                b.AddString(lvl + 1, "functionName");
                b.AddString(lvl + 1, "data");
                b.AddPPtr(lvl + 1, "PPtr<Object>", "objectReferenceParameter");
                b.Add(lvl + 1, "float", "floatParameter", 4);
                b.Add(lvl + 1, "int", "intParameter", 4);
                b.Add(lvl + 1, "int", "messageOptions", 4);
            });
            b.Add(1, "int", "m_ClipTag", 4);
            b.Add(1, "int", "m_TotalSize", 4);
            return b.Build();
        }

        private static TypeTree BuildCustomAnimatorControllerTypeTree()
        {
            var b = new TypeTreeBuilder();
            b.Add(0, "AnimatorController", "Base", -1);
            b.AddString(1, "m_Name");
            b.Add(1, "unsigned int", "m_ControllerSize", 4);
            b.Add(1, "OffsetPtr", "m_Controller", -1);
            b.Add(2, "ControllerConstant", "data", -1);
            b.AddVector(3, "m_LayerArray", lvl =>
            {
                b.Add(lvl, "OffsetPtr", "data", -1);
                b.Add(lvl + 1, "LayerConstant", "data", -1);
                b.Add(lvl + 2, "unsigned int", "m_StateMachineIndex", 4);
                b.Add(lvl + 2, "unsigned int", "m_StateMachineMotionSetIndex", 4);
                b.Add(lvl + 2, "HumanPoseMask", "m_BodyMask", 12);
                b.Add(lvl + 3, "unsigned int", "word0", 4);
                b.Add(lvl + 3, "unsigned int", "word1", 4);
                b.Add(lvl + 3, "unsigned int", "word2", 4);
                b.Add(lvl + 2, "OffsetPtr", "m_SkeletonMask", -1);
                b.Add(lvl + 3, "SkeletonMask", "data", -1);
                b.AddVector(lvl + 4, "m_Data", dl => b.Add(dl, "int", "data", 4));
                b.Add(lvl + 2, "unsigned int", "m_Binding", 4);
                b.Add(lvl + 2, "int", "m_LayerBlendingMode", 4);
                b.Add(lvl + 2, "float", "m_DefaultWeight", 4);
                b.Add(lvl + 2, "bool", "m_IKPass", 1);
                b.Add(lvl + 2, "bool", "m_SyncedLayerAffectsTiming", 1, align: true);
                b.Add(lvl + 2, "int", "m_CustomLayerTag", 4); // EXTRA!
            });
            b.AddVector(3, "m_StateMachineArray", lvl =>
            {
                b.Add(lvl, "OffsetPtr", "data", -1);
                b.Add(lvl + 1, "StateMachineConstant", "data", -1);
                b.AddVector(lvl + 2, "m_StateConstantArray", sl => b.Add(sl, "int", "data", 4));
                b.AddVector(lvl + 2, "m_AnyStateTransitionConstantArray", sl => b.Add(sl, "int", "data", 4));
                b.AddVector(lvl + 2, "m_SelectorStateConstantArray", sl => b.Add(sl, "int", "data", 4));
                b.Add(lvl + 2, "unsigned int", "m_DefaultState", 4);
                b.Add(lvl + 2, "unsigned int", "m_MotionSetCount", 4);
            });
            b.Add(3, "OffsetPtr", "m_Values", -1);
            b.Add(4, "ValueArrayConstant", "data", -1);
            b.AddVector(5, "m_ValueArray", lvl => b.Add(lvl, "int", "data", 4));
            b.Add(3, "OffsetPtr", "m_DefaultValues", -1);
            b.Add(4, "ValueArray", "data", -1);
            b.AddVector(5, "m_PositionValues", lvl => b.AddVector3(lvl, "data"));
            b.AddVector(5, "m_QuaternionValues", lvl => b.AddVector4(lvl, "data"));
            b.AddVector(5, "m_ScaleValues", lvl => b.AddVector3(lvl, "data"));
            b.AddVector(5, "m_FloatValues", lvl => b.Add(lvl, "float", "data", 4));
            b.AddVector(5, "m_IntValues", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(5, "m_BoolValues", lvl => b.Add(lvl, "bool", "data", 1), alignArray: true);
            b.Add(3, "int", "m_ClothCalculatorType", 4); // EXTRA!
            // Renamed map m_TOSData!
            b.AddMap(1, "m_TOSData",
                lvl => b.Add(lvl, "unsigned int", "first", 4),
                lvl => b.AddString(lvl, "second"));
            b.AddVector(1, "m_AnimationClips", lvl => b.AddPPtr(lvl, "PPtr<AnimationClip>", "data"));
            b.Add(1, "StateMachineBehaviourVectorDescription", "m_StateMachineBehaviourVectorDescription", -1);
            b.AddVector(2, "m_StateMachineBehaviourRanges", lvl => b.Add(lvl, "int", "data", 4));
            b.AddVector(2, "m_StateMachineBehaviourIndices", lvl => b.Add(lvl, "unsigned int", "data", 4));
            b.AddVector(1, "m_StateMachineBehaviours", lvl => b.AddPPtr(lvl, "PPtr<MonoBehaviour>", "data"));
            b.Add(1, "bool", "m_MultiThreadedStateMachine", 1, align: true);
            b.Add(1, "int", "m_ClothCalculatorType", 4);
            b.Add(1, "bool", "m_EnableOptClipBindings", 1, align: true);
            b.Add(1, "int", "m_ReserveCount", 4);
            return b.Build();
        }

        private static TypeTree BuildCustomSkinnedMeshRendererTypeTree()
        {
            var b = new TypeTreeBuilder();
            b.Add(0, "SkinnedMeshRenderer", "Base", -1);
            b.AddPPtr(1, "PPtr<GameObject>", "m_GameObject");
            b.Add(1, "bool", "m_Enabled", 1);
            b.Add(1, "bool", "m_RealtimeShadowCaster", 1, align: true); // EXTRA!
            b.Add(1, "int", "m_SubMeshRenderMode", 4); // EXTRA!
            b.Add(1, "int", "m_CharacterIndex", 4); // EXTRA!
            b.AddVector(1, "m_Materials", lvl => b.AddPPtr(lvl, "PPtr<Material>", "data"));
            b.AddPPtr(1, "PPtr<Transform>", "m_SkinningRoot"); // EXTRA!
            b.Add(1, "int", "m_Quality", 4);
            b.Add(1, "bool", "m_UpdateWhenOffscreen", 1, align: true);
            b.AddPPtr(1, "PPtr<Mesh>", "m_Mesh");
            b.AddVector(1, "m_Bones", lvl => b.AddPPtr(lvl, "PPtr<Transform>", "data"));
            b.AddVector(1, "m_BlendShapeWeights", lvl => b.Add(lvl, "float", "data", 4));
            b.AddPPtr(1, "PPtr<Transform>", "m_RootBone");
            b.AddAABB(1, "m_AABB");
            b.Add(1, "bool", "m_DirtyAABB", 1, align: true);
            return b.Build();
        }

        private static byte[] BuildSerializedFileV22(
            string unityVersion,
            bool enableTypeTree,
            (int ClassId, byte[] OldTypeHash, TypeTree? Tree)[] types,
            (long PathId, int TypeIndex, byte[] Payload)[] objects)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(enableTypeTree);

            bw.Write(types.Length);
            foreach (var (classId, oldTypeHash, tree) in types)
            {
                bw.Write(classId);
                bw.Write(false); // m_IsStrippedType
                bw.Write((short)-1); // m_ScriptTypeIndex
                bw.Write(oldTypeHash.Length == 16 ? oldTypeHash : new byte[16]);
                if (enableTypeTree)
                {
                    WriteTypeTreeBlob(bw, tree ?? new TypeTree { m_Nodes = [] });
                    bw.Write(0); // m_TypeDependencies count
                }
            }

            // Compute object offsets relative to dataOffset
            var starts = new long[objects.Length];
            long cursor = 0;
            for (int i = 0; i < objects.Length; i++)
            {
                starts[i] = cursor;
                cursor += objects[i].Payload.Length;
                cursor = (cursor + 7) & ~7L;
            }

            bw.Write(objects.Length);
            for (int i = 0; i < objects.Length; i++)
            {
                Align4(bw, ms);
                bw.Write(objects[i].PathId);
                bw.Write(starts[i]);
                bw.Write((uint)objects[i].Payload.Length);
                bw.Write(objects[i].TypeIndex);
            }

            bw.Write(0); // script types
            bw.Write(0); // externals
            bw.Write(0); // ref types
            bw.Write((byte)0); // userInformation

            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0) bw.Write((byte)0);
            long dataOffset = ms.Position;

            for (int i = 0; i < objects.Length; i++)
            {
                bw.Write(objects[i].Payload);
                while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
            }

            bw.Flush();
            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
            return bytes;
        }

        private static void WriteTypeTreeBlob(BinaryWriter bw, TypeTree tree)
        {
            var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
            using var strMs = new MemoryStream();
            uint InternString(string s)
            {
                if (stringOffsets.TryGetValue(s, out uint off))
                {
                    return off;
                }
                uint pos = (uint)strMs.Position;
                byte[] utf8 = Encoding.UTF8.GetBytes(s);
                strMs.Write(utf8, 0, utf8.Length);
                strMs.WriteByte(0);
                stringOffsets[s] = pos;
                return pos;
            }

            var nodes = tree.m_Nodes;
            var encodedNodes = new (ushort Version, byte Level, byte TypeFlags, uint TypeOff, uint NameOff, int ByteSize, int Index, int MetaFlag)[nodes.Count];
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                encodedNodes[i] = (
                    (ushort)n.m_Version,
                    (byte)n.m_Level,
                    (byte)n.m_TypeFlags,
                    InternString(n.m_Type ?? string.Empty),
                    InternString(n.m_Name ?? string.Empty),
                    n.m_ByteSize,
                    i,
                    n.m_MetaFlag);
            }

            byte[] strBuf = strMs.ToArray();
            bw.Write(nodes.Count);
            bw.Write(strBuf.Length);
            for (int i = 0; i < encodedNodes.Length; i++)
            {
                var e = encodedNodes[i];
                bw.Write(e.Version);
                bw.Write(e.Level);
                bw.Write(e.TypeFlags);
                bw.Write(e.TypeOff);
                bw.Write(e.NameOff);
                bw.Write(e.ByteSize);
                bw.Write(e.Index);
                bw.Write(e.MetaFlag);
                bw.Write(0UL); // m_RefTypeHash (v19+ 32-byte node)
            }
            bw.Write(strBuf);
        }

        private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            bw.Write(utf8.Length);
            bw.Write(utf8);
            Align4(bw, ms);
        }

        private static void Align4(BinaryWriter bw, MemoryStream ms)
        {
            while ((ms.Position & 3) != 0)
            {
                bw.Write((byte)0);
            }
        }

        private static void WriteAABB(BinaryWriter bw, Vector3 center, Vector3 extent)
        {
            bw.Write(center.X); bw.Write(center.Y); bw.Write(center.Z);
            bw.Write(extent.X); bw.Write(extent.Y); bw.Write(extent.Z);
        }

        private static void WriteEmptyCompressedMesh(BinaryWriter bw, MemoryStream ms)
        {
            // 5 PackedFloatVectors: m_Vertices, m_UV, m_Normals, m_Tangents, m_FloatColors
            // 6 PackedIntVectors: m_Weights, m_NormalSigns, m_TangentSigns, m_BoneIndices, m_Triangles
            WriteEmptyPackedFloat(bw, ms); // m_Vertices
            WriteEmptyPackedFloat(bw, ms); // m_UV
            WriteEmptyPackedFloat(bw, ms); // m_Normals
            WriteEmptyPackedFloat(bw, ms); // m_Tangents
            WriteEmptyPackedInt(bw, ms);   // m_Weights
            WriteEmptyPackedInt(bw, ms);   // m_NormalSigns
            WriteEmptyPackedInt(bw, ms);   // m_TangentSigns
            WriteEmptyPackedFloat(bw, ms); // m_FloatColors
            WriteEmptyPackedInt(bw, ms);   // m_BoneIndices
            WriteEmptyPackedInt(bw, ms);   // m_Triangles
            bw.Write(0u); // m_UVInfo
        }

        private static void WriteEmptyPackedFloat(BinaryWriter bw, MemoryStream ms)
        {
            bw.Write(0u); bw.Write(0f); bw.Write(0f); bw.Write(0); bw.Write((byte)0); Align4(bw, ms);
        }

        private static void WriteEmptyPackedInt(BinaryWriter bw, MemoryStream ms)
        {
            bw.Write(0u); bw.Write(0); bw.Write((byte)0); Align4(bw, ms);
        }

        private sealed class TypeTreeBuilder
        {
            private readonly List<TypeTreeNode> _nodes = [];

            public void Add(int level, string type, string name, int byteSize, bool align = false, int typeFlags = 0)
            {
                _nodes.Add(new TypeTreeNode
                {
                    m_Version = 1,
                    m_Level = level,
                    m_Type = type,
                    m_Name = name,
                    m_ByteSize = byteSize,
                    m_Index = _nodes.Count,
                    m_TypeFlags = typeFlags,
                    m_MetaFlag = align ? 0x4000 : 0
                });
            }

            public void AddString(int level, string name)
            {
                Add(level, "string", name, -1);
                Add(level + 1, "Array", "Array", -1, align: true, typeFlags: 1);
                Add(level + 2, "int", "size", 4);
                Add(level + 2, "char", "data", 1);
            }

            public void AddTypelessData(int level, string name, bool align = false)
            {
                Add(level, "TypelessData", name, -1, align: align, typeFlags: 1);
                Add(level + 1, "int", "size", 4);
                Add(level + 1, "UInt8", "data", 1);
            }

            public void AddVector(int level, string name, Action<int> addElement, bool alignArray = false)
            {
                Add(level, "vector", name, -1);
                Add(level + 1, "Array", "Array", -1, align: alignArray, typeFlags: 1);
                Add(level + 2, "int", "size", 4);
                addElement(level + 2);
            }

            public void AddMap(int level, string name, Action<int> addKey, Action<int> addValue)
            {
                Add(level, "map", name, -1);
                Add(level + 1, "Array", "Array", -1, typeFlags: 1);
                Add(level + 2, "int", "size", 4);
                Add(level + 2, "pair", "data", -1);
                addKey(level + 3);
                addValue(level + 3);
            }

            public void AddPPtr(int level, string type, string name)
            {
                Add(level, type, name, 12);
                Add(level + 1, "int", "m_FileID", 4);
                Add(level + 1, "SInt64", "m_PathID", 8);
            }

            public void AddAssetInfo(int level, string name)
            {
                Add(level, "AssetInfo", name, 20);
                Add(level + 1, "int", "preloadIndex", 4);
                Add(level + 1, "int", "preloadSize", 4);
                AddPPtr(level + 1, "PPtr<Object>", "asset");
            }

            public void AddVector3(int level, string name)
            {
                Add(level, "Vector3f", name, 12);
                Add(level + 1, "float", "x", 4);
                Add(level + 1, "float", "y", 4);
                Add(level + 1, "float", "z", 4);
            }

            public void AddVector4(int level, string name)
            {
                Add(level, "float4", name, 16);
                Add(level + 1, "float", "x", 4);
                Add(level + 1, "float", "y", 4);
                Add(level + 1, "float", "z", 4);
                Add(level + 1, "float", "w", 4);
            }

            public void AddMatrix4x4(int level, string name)
            {
                Add(level, "Matrix4x4f", name, 64);
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 4; c++)
                        Add(level + 1, "float", $"e{r}{c}", 4);
            }

            public void AddAABB(int level, string name)
            {
                Add(level, "AABB", name, 24);
                AddVector3(level + 1, "m_Center");
                AddVector3(level + 1, "m_Extent");
            }

            public void AddHash128(int level, string name)
            {
                Add(level, "Hash128", name, 16);
                for (int i = 0; i < 16; i++)
                    Add(level + 1, "UInt8", $"bytes[{i}]", 1);
            }

            public void AddStreamingInfo(int level, string name)
            {
                Add(level, "StreamingInfo", name, -1);
                Add(level + 1, "UInt64", "offset", 8);
                Add(level + 1, "unsigned int", "size", 4);
                AddString(level + 1, "path");
            }

            public void AddCompressedMesh(int level, string name)
            {
                Add(level, "CompressedMesh", name, -1);
                AddPackedFloat(level + 1, "m_Vertices");
                AddPackedFloat(level + 1, "m_UV");
                AddPackedFloat(level + 1, "m_Normals");
                AddPackedFloat(level + 1, "m_Tangents");
                AddPackedInt(level + 1, "m_Weights");
                AddPackedInt(level + 1, "m_NormalSigns");
                AddPackedInt(level + 1, "m_TangentSigns");
                AddPackedFloat(level + 1, "m_FloatColors");
                AddPackedInt(level + 1, "m_BoneIndices");
                AddPackedInt(level + 1, "m_Triangles");
                Add(level + 1, "unsigned int", "m_UVInfo", 4);
            }

            private void AddPackedFloat(int level, string name)
            {
                Add(level, "PackedBitVector", name, -1);
                Add(level + 1, "unsigned int", "m_NumItems", 4);
                Add(level + 1, "float", "m_Range", 4);
                Add(level + 1, "float", "m_Start", 4);
                AddVector(level + 1, "m_Data", lvl => b_AddByte(lvl), alignArray: true);
                Add(level + 1, "UInt8", "m_BitSize", 1, align: true);
            }

            private void AddPackedInt(int level, string name)
            {
                Add(level, "PackedBitVector", name, -1);
                Add(level + 1, "unsigned int", "m_NumItems", 4);
                AddVector(level + 1, "m_Data", lvl => b_AddByte(lvl), alignArray: true);
                Add(level + 1, "UInt8", "m_BitSize", 1, align: true);
            }

            private void b_AddByte(int level) => Add(level, "UInt8", "data", 1);

            public TypeTree Build() => new() { m_Nodes = _nodes };
        }

        #endregion
    }
}
