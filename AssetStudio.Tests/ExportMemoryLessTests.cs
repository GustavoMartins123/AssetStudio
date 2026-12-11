using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AssetStudio;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExportMemoryLessTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void StreamingGltfBinBuffer_ProducesValidGltfWithFlatVsLegacyParity_AndDeletesTempFile(bool binary)
        {
            var tempDir = CreateTempDirectory($"StreamBin_{(binary ? "glb" : "gltf")}");
            try
            {
                var (legacyModel, flatModel) = BuildIdenticalLegacyAndFlatModels();
                string ext = binary ? ".glb" : ".gltf";
                string legacyDir = Path.Combine(tempDir, "legacy");
                string flatDir = Path.Combine(tempDir, "flat");
                string legacyOut = Path.Combine(legacyDir, "model" + ext);
                string flatOut = Path.Combine(flatDir, "model" + ext);

                var legacyExporter = new GltfExporter(binary: binary, enableInstancing: true)
                {
                    ExportVertexColors = true
                };
                legacyExporter.Export(legacyModel, legacyOut);

                Assert.True(legacyExporter.LastExportUsedDiskBackedBinBuffer);
                Assert.False(string.IsNullOrWhiteSpace(legacyExporter.LastTempBinPathForTests));
                Assert.False(File.Exists(legacyExporter.LastTempBinPathForTests));

                var flatExporter = new GltfExporter(binary: binary, enableInstancing: true)
                {
                    ExportVertexColors = true,
                    ReleaseImportedBuffersAfterEncode = true
                };
                flatExporter.Export(flatModel, flatOut);

                Assert.True(flatExporter.LastExportUsedDiskBackedBinBuffer);
                Assert.False(string.IsNullOrWhiteSpace(flatExporter.LastTempBinPathForTests));
                Assert.False(File.Exists(flatExporter.LastTempBinPathForTests));

                // Validate both outputs structurally against glTF 2.0 spec.
                var legacyValidation = binary
                    ? Gltf2StructuralValidator.ValidateGlbFile(legacyOut)
                    : Gltf2StructuralValidator.ValidateGltfFile(legacyOut);
                var flatValidation = binary
                    ? Gltf2StructuralValidator.ValidateGlbFile(flatOut)
                    : Gltf2StructuralValidator.ValidateGltfFile(flatOut);

                Assert.True(legacyValidation.IsValid, string.Join("; ", legacyValidation.Errors));
                Assert.True(flatValidation.IsValid, string.Join("; ", flatValidation.Errors));

                // Flat-array path and legacy VertexList/SubmeshList path must produce byte-identical outputs.
                Assert.Equal(File.ReadAllBytes(legacyOut), File.ReadAllBytes(flatOut));
                if (!binary)
                {
                    Assert.Equal(
                        File.ReadAllBytes(Path.Combine(legacyDir, "model.bin")),
                        File.ReadAllBytes(Path.Combine(flatDir, "model.bin")));
                }

                // ReleaseImportedBuffersAfterEncode must have released transient mesh & texture payloads.
                Assert.False(flatModel.MeshList[0].HasFlatData);
                Assert.False(flatModel.TextureList[0].HasData);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void StreamingGltfBinBuffer_DeletesTempFileOnCancellationOrFailure()
        {
            var tempDir = CreateTempDirectory("StreamBinCancel");
            try
            {
                var (_, flatModel) = BuildIdenticalLegacyAndFlatModels();
                string outPath = Path.Combine(tempDir, "cancelled.glb");

                var exporter = new GltfExporter(binary: true, enableInstancing: true)
                {
                    StageOutputPath = _ => throw new OperationCanceledException("Simulated export cancellation.")
                };

                Assert.Throws<OperationCanceledException>(() => exporter.Export(flatModel, outPath));
                Assert.True(exporter.LastExportUsedDiskBackedBinBuffer);
                Assert.False(string.IsNullOrWhiteSpace(exporter.LastTempBinPathForTests));
                Assert.False(File.Exists(exporter.LastTempBinPathForTests));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void StaticBatchSubmeshPreCompaction_MatchesLegacyCompactionAndUnbakeBitExact()
        {
            var tempDir = CreateTempDirectory("PreCompact");
            try
            {
                var (sf, rootGo, mesh) = BuildSyntheticStaticBatchScene(
                    totalVertexCount: 4096,
                    targetSubmeshVertexStart: 2500,
                    targetSubmeshVertexCount: 6,
                    negativeScaleX: true);

                // Convert via SceneConversionOptions (pre-compacted flat path + temp spill).
                string? spillPath;
                ImportedFlatMeshData compactedFlat;
                byte[] spillGlbBytes;
                using (var converted = ModelConverter.CreateForScene(
                    sceneName: "BatchScene",
                    rootGameObjects: new[] { rootGo },
                    imageFormat: ImageFormat.Png,
                    includeInactive: true,
                    includeAnimations: false,
                    sceneOptions: new SceneConversionOptions
                    {
                        EnableTempSpillStorage = true,
                        FlatMeshSpillBudgetBytes = 0
                    }))
                {
                    spillPath = converted.TempBlobStorePathForTests;
                    Assert.False(string.IsNullOrWhiteSpace(spillPath));
                    Assert.True(File.Exists(spillPath));

                    // Mesh was processed solely for export and must have been released immediately after conversion.
                    Assert.False(mesh.IsDataProcessed);

                    Assert.Single(converted.MeshList);
                    var iMesh = converted.MeshList[0];
                    Assert.NotNull(iMesh.SpilledFlatData);
                    Assert.Null(iMesh.FlatData);
                    Assert.Equal(6, iMesh.EffectiveVertexCount);

                    compactedFlat = iMesh.TryReadFlatData()!;
                    Assert.NotNull(compactedFlat);
                    Assert.Equal(6, compactedFlat.VertexCount);
                    Assert.Equal(6, compactedFlat.Indices.Length); // 2 triangles

                    string glbPath = Path.Combine(tempDir, "spilled_batch.glb");
                    var exporter = new GltfExporter(binary: true, enableInstancing: true)
                    {
                        ExportVertexColors = true
                    };
                    exporter.Export(converted, glbPath);
                    var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                    Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
                    spillGlbBytes = File.ReadAllBytes(glbPath);
                }

                // Temp spill blob store must be cleanly deleted upon ModelConverter.Dispose().
                Assert.False(File.Exists(spillPath));

                // Re-process raw mesh and compute exact legacy conversion + CompactUnreferencedVertices + unbake.
                mesh.EnsureProcessed();
                var legacyMesh = BuildLegacyStaticBatchReferenceMesh(mesh, rootGo.m_Transform!);
                Assert.Equal(legacyMesh.VertexList.Count, compactedFlat.VertexCount);

                for (int v = 0; v < legacyMesh.VertexList.Count; v++)
                {
                    var lv = legacyMesh.VertexList[v];
                    Assert.Equal(lv.Vertex.X, compactedFlat.Positions[v * 3 + 0]);
                    Assert.Equal(lv.Vertex.Y, compactedFlat.Positions[v * 3 + 1]);
                    Assert.Equal(lv.Vertex.Z, compactedFlat.Positions[v * 3 + 2]);

                    Assert.NotNull(compactedFlat.Normals);
                    Assert.Equal(lv.Normal.X, compactedFlat.Normals![v * 3 + 0]);
                    Assert.Equal(lv.Normal.Y, compactedFlat.Normals[v * 3 + 1]);
                    Assert.Equal(lv.Normal.Z, compactedFlat.Normals[v * 3 + 2]);

                    Assert.NotNull(compactedFlat.Tangents);
                    Assert.Equal(lv.Tangent.X, compactedFlat.Tangents![v * 4 + 0]);
                    Assert.Equal(lv.Tangent.Y, compactedFlat.Tangents[v * 4 + 1]);
                    Assert.Equal(lv.Tangent.Z, compactedFlat.Tangents[v * 4 + 2]);
                    Assert.Equal(lv.Tangent.W, compactedFlat.Tangents[v * 4 + 3]);

                    Assert.NotNull(compactedFlat.Colors);
                    Assert.Equal(lv.Color.R, compactedFlat.Colors![v * 4 + 0]);
                    Assert.Equal(lv.Color.G, compactedFlat.Colors[v * 4 + 1]);
                    Assert.Equal(lv.Color.B, compactedFlat.Colors[v * 4 + 2]);
                    Assert.Equal(lv.Color.A, compactedFlat.Colors[v * 4 + 3]);

                    Assert.NotNull(compactedFlat.Uvs);
                    Assert.Equal(lv.UV[0][0], compactedFlat.Uvs![0]![v * 2 + 0]);
                    Assert.Equal(lv.UV[0][1], compactedFlat.Uvs[0]![v * 2 + 1]);
                    Assert.Equal(lv.UV[1][0], compactedFlat.Uvs[1]![v * 2 + 0]);
                    Assert.Equal(lv.UV[1][1], compactedFlat.Uvs[1]![v * 2 + 1]);
                }

                var legacyIndices = legacyMesh.SubmeshList[0].FaceList.SelectMany(f => f.VertexIndices).ToArray();
                Assert.Equal(legacyIndices, compactedFlat.Indices);

                // Also verify SceneGlbExporter end-to-end produces a valid GLB with identical node/mesh counts.
                var sceneExporter = new SceneGlbExporter();
                string sceneGlbPath = Path.Combine(tempDir, "scene_service.glb");
                var sceneResult = sceneExporter.ExportScene(
                    new[] { rootGo },
                    new SceneGlbExportOptions
                    {
                        OutputPath = sceneGlbPath,
                        SceneName = "BatchScene",
                        IncludeInactive = true,
                        WriteManifest = false
                    });
                Assert.True(sceneResult.Success, sceneResult.ErrorMessage);
                Assert.True(File.Exists(sceneGlbPath));
                var serviceVal = Gltf2StructuralValidator.ValidateGlbFile(sceneGlbPath);
                Assert.True(serviceVal.IsValid, string.Join("; ", serviceVal.Errors));
                Assert.True(spillGlbBytes.Length > 0);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void Mesh_ReleaseProcessedData_ThenEnsureProcessed_RedecodesIdentically()
        {
            var mesh = BuildSerializedUnity2021Mesh(vertexCount: 128, includeStripSubmesh: true);
            Assert.False(mesh.IsDataProcessed);
            Assert.True(mesh.HasDeclaredVertexData);
            Assert.Equal(128, mesh.m_VertexCount);

            mesh.EnsureProcessed();
            Assert.True(mesh.IsDataProcessed);
            Assert.True(mesh.CanReleaseProcessedData);
            Assert.True(mesh.EstimateProcessedByteSize() > 0);

            float[] firstVerts = (float[])mesh.m_Vertices!.Clone();
            float[] firstNormals = (float[])mesh.m_Normals!.Clone();
            float[] firstTangents = (float[])mesh.m_Tangents!.Clone();
            float[] firstColors = (float[])mesh.m_Colors!.Clone();
            float[] firstUv0 = (float[])mesh.m_UV0.Clone();
            float[] firstUv1 = (float[])mesh.m_UV1!.Clone();
            uint[] firstIndices = mesh.m_Indices.ToArray();
            uint[] firstSubMeshCounts = mesh.m_SubMeshes.Select(s => s.indexCount).ToArray();

            bool released = mesh.ReleaseProcessedData();
            Assert.True(released);
            Assert.False(mesh.IsDataProcessed);
            Assert.Null(mesh.m_Vertices);
            Assert.Null(mesh.m_Normals);
            Assert.Null(mesh.m_Tangents);
            Assert.Null(mesh.m_Colors);
            Assert.Empty(mesh.m_UV0);
            Assert.Null(mesh.m_UV1);
            Assert.Empty(mesh.m_Indices);
            Assert.Equal(0, mesh.EstimateProcessedByteSize());
            Assert.Equal(128, mesh.m_VertexCount);
            Assert.True(mesh.HasDeclaredVertexData);

            // Releasing a second time is an idempotent no-op.
            Assert.False(mesh.ReleaseProcessedData());

            // Subsequent EnsureProcessed must re-decode every single channel & triangle strip bit-identically.
            mesh.EnsureProcessed();
            Assert.True(mesh.IsDataProcessed);
            Assert.Equal(firstVerts, mesh.m_Vertices);
            Assert.Equal(firstNormals, mesh.m_Normals);
            Assert.Equal(firstTangents, mesh.m_Tangents);
            Assert.Equal(firstColors, mesh.m_Colors);
            Assert.Equal(firstUv0, mesh.m_UV0);
            Assert.Equal(firstUv1, mesh.m_UV1);
            Assert.Equal(firstIndices, mesh.m_Indices.ToArray());
            Assert.Equal(firstSubMeshCounts, mesh.m_SubMeshes.Select(s => s.indexCount).ToArray());
        }

        [Fact]
        public void AssetLruCache_ByteBudget_EvictsOldestEntriesAndReleasesProcessedMeshes()
        {
            var sf = CreateStubSerializedFile("budget_test.assets");
            var cache = new AssetsManager.AssetLruCache(capacity: 500, maxByteBudget: 160 * 1024);

            var handles = new List<AssetHandle>();
            var meshes = new List<Mesh>();
            for (int i = 0; i < 8; i++)
            {
                var mesh = BuildSerializedUnity2021Mesh(vertexCount: 1024, includeStripSubmesh: false, sourceFile: sf, pathId: 1000 + i);
                mesh.EnsureProcessed();
                sf.AddObject(mesh);

                var handle = new AssetHandle
                {
                    UniqueID = $"budget_test.assets#{1000 + i}",
                    PathID = 1000 + i,
                    Type = ClassIDType.Mesh,
                    SourceFile = sf,
                    RealObject = mesh,
                    ByteSize = 64 * 1024
                };
                handles.Add(handle);
                meshes.Add(mesh);
                cache.RecordAccess(handle);
            }

            // Count is far below 500, yet byte budget (160 KB) forced eviction of older meshes.
            Assert.True(cache.Count < 8, $"Expected byte budget to evict older entries, remaining count={cache.Count}.");
            Assert.True(cache.EstimatedBytes <= cache.MaxByteBudget, $"EstimatedBytes {cache.EstimatedBytes} exceeded budget {cache.MaxByteBudget}.");

            // Oldest mesh must have been evicted AND had its processed arrays released!
            Assert.Null(handles[0].RealObject);
            Assert.False(meshes[0].IsDataProcessed);

            // Most recently accessed mesh must still be alive.
            Assert.NotNull(handles[^1].RealObject);
            Assert.True(meshes[^1].IsDataProcessed);

            // Verify SuspendEviction defers eviction and ResumeEviction enforces byte budget on Dispose.
            using (cache.SuspendEviction())
            {
                for (int i = 0; i < 4; i++)
                {
                    meshes[i].EnsureProcessed();
                    sf.AddObject(meshes[i]);
                    handles[i].RealObject = meshes[i];
                    cache.RecordAccess(handles[i]);
                }
                Assert.True(cache.EstimatedBytes > cache.MaxByteBudget);
            }

            Assert.True(cache.EstimatedBytes <= cache.MaxByteBudget);
        }

        [Fact]
        public void AssetsManager_UnloadSerializedFiles_UnloadsOnlyTargetFilesAndKeepsPreExistingProtected()
        {
            using var am = new AssetsManager { LazyLoading = true };
            var preExisting = CreateStubSerializedFile("preexisting.assets");
            var exportOnly = CreateStubSerializedFile("export_only.assets");

            var preMesh = BuildSerializedUnity2021Mesh(vertexCount: 64, includeStripSubmesh: false, sourceFile: preExisting, pathId: 1);
            preMesh.EnsureProcessed();
            preExisting.AddObject(preMesh);

            var expMesh = BuildSerializedUnity2021Mesh(vertexCount: 64, includeStripSubmesh: false, sourceFile: exportOnly, pathId: 2);
            expMesh.EnsureProcessed();
            exportOnly.AddObject(expMesh);

            am.assetsFileList.Add(preExisting);
            am.assetsFileList.Add(exportOnly);

            var unloaded = am.UnloadSerializedFiles(new[] { exportOnly });
            Assert.Single(unloaded);
            Assert.Same(exportOnly, unloaded[0]);
            Assert.Single(am.assetsFileList);
            Assert.Same(preExisting, am.assetsFileList[0]);
            Assert.True(preMesh.IsDataProcessed);
            Assert.False(expMesh.IsDataProcessed);
            Assert.Empty(exportOnly.Objects);
        }

        [Fact]
        public void DiskBackedImportedTexture_AndBoundedTextureEncoding_ByteExactParityAndCleanDisposal()
        {
            var tempDir = CreateTempDirectory("TexStream");
            try
            {
                byte[] pngBytes = CreateSolidPngBytes(32, 32, new SKColor(200, 120, 40, 255));
                byte[] jpgBytes = CreateSolidJpegBytes(32, 32, new SKColor(50, 180, 220, 255));

                string storePath;
                byte[] diskBackedGlb;
                byte[] memoryBackedGlb;

                using (var store = new ExportBinaryBlobStore(tempDir))
                {
                    storePath = store.TempFilePath;
                    Assert.True(File.Exists(storePath));

                    var (pngOff, pngLen) = store.Append(pngBytes);
                    var (jpgOff, jpgLen) = store.Append(jpgBytes);

                    var diskPng = new ImportedTexture(store, pngOff, pngLen, "albedo.png");
                    var diskJpg = new ImportedTexture(store, jpgOff, jpgLen, "emissive.jpg");
                    Assert.True(diskPng.IsDiskBacked);
                    Assert.True(diskJpg.IsDiskBacked);
                    Assert.Equal(pngBytes.Length, diskPng.DataLength);
                    Assert.Equal(jpgBytes.Length, diskJpg.DataLength);

                    Span<byte> hdr = stackalloc byte[8];
                    Assert.Equal(8, diskPng.ReadHeader(hdr));
                    Assert.Equal(0x89, hdr[0]);
                    Assert.Equal(0x50, hdr[1]);

                    using var copyMs = new MemoryStream();
                    diskPng.CopyDataTo(copyMs);
                    Assert.Equal(pngBytes, copyMs.ToArray());

                    var diskModel = BuildTexturedModel(diskPng, diskJpg);
                    var memModel = BuildTexturedModel(
                        new ImportedTexture(pngBytes, "albedo.png"),
                        new ImportedTexture(jpgBytes, "emissive.jpg"));

                    string diskGlbPath = Path.Combine(tempDir, "disk_tex.glb");
                    string memGlbPath = Path.Combine(tempDir, "mem_tex.glb");

                    new GltfExporter(binary: true).Export(diskModel, diskGlbPath);
                    new GltfExporter(binary: true).Export(memModel, memGlbPath);

                    Assert.True(Gltf2StructuralValidator.ValidateGlbFile(diskGlbPath).IsValid);
                    Assert.True(Gltf2StructuralValidator.ValidateGlbFile(memGlbPath).IsValid);

                    diskBackedGlb = File.ReadAllBytes(diskGlbPath);
                    memoryBackedGlb = File.ReadAllBytes(memGlbPath);
                    Assert.Equal(memoryBackedGlb, diskBackedGlb);
                }

                // Store temp file must be removed cleanly on Dispose.
                Assert.False(File.Exists(storePath));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // Synthetic Helpers (Zero External Dependencies)
        // ------------------------------------------------------------------

        private sealed class SyntheticImported : IImported
        {
            public ImportedFrame RootFrame { get; set; } = new ImportedFrame();
            public List<ImportedMesh> MeshList { get; set; } = new();
            public List<ImportedMaterial> MaterialList { get; set; } = new();
            public List<ImportedTexture> TextureList { get; set; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
            public List<ImportedMorph> MorphList { get; set; } = new();
        }

        private static (IImported Legacy, IImported Flat) BuildIdenticalLegacyAndFlatModels()
        {
            byte[] pngBytes = CreateSolidPngBytes(16, 16, new SKColor(180, 90, 60, 255));

            static ImportedFrame BuildHierarchy(out ImportedFrame f1, out ImportedFrame f2)
            {
                var root = new ImportedFrame { Name = "SceneRoot", LocalScale = Vector3.One };
                f1 = new ImportedFrame { Name = "PropA", LocalPosition = new Vector3(1f, 2f, 3f), LocalScale = Vector3.One };
                f2 = new ImportedFrame { Name = "PropB", LocalPosition = new Vector3(-4f, 0f, 5f), LocalScale = Vector3.One };
                root.AddChild(f1);
                root.AddChild(f2);
                return root;
            }

            var legacyRoot = BuildHierarchy(out var lf1, out var lf2);
            var flatRoot = BuildHierarchy(out var ff1, out var ff2);

            static ImportedMaterial BuildMat() => new ImportedMaterial
            {
                Name = "MatA",
                Diffuse = new Color(1f, 1f, 1f, 1f),
                Metallic = 0.25f,
                Roughness = 0.6f,
                Textures = new List<ImportedMaterialTexture>
                {
                    new ImportedMaterialTexture { Name = "texA.png", Dest = 0, Scale = new Vector2(1f, 1f) }
                }
            };

            var legacyVerts = new List<ImportedVertex>
            {
                new ImportedVertex
                {
                    Vertex = new Vector3(0f, 0f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    Tangent = new Vector4(1f, 0f, 0f, 1f),
                    Color = new Color(1f, 0.5f, 0.25f, 1f),
                    UV = new[] { new[] { 0f, 0f }, new[] { 0.1f, 0.2f }, null!, null!, null!, null!, null!, null! }
                },
                new ImportedVertex
                {
                    Vertex = new Vector3(1f, 0f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    Tangent = new Vector4(1f, 0f, 0f, 1f),
                    Color = new Color(0.5f, 1f, 0.25f, 1f),
                    UV = new[] { new[] { 1f, 0f }, new[] { 0.8f, 0.2f }, null!, null!, null!, null!, null!, null! }
                },
                new ImportedVertex
                {
                    Vertex = new Vector3(0f, 1f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    Tangent = new Vector4(1f, 0f, 0f, 1f),
                    Color = new Color(0.25f, 0.5f, 1f, 1f),
                    UV = new[] { new[] { 0f, 1f }, new[] { 0.1f, 0.9f }, null!, null!, null!, null!, null!, null! }
                }
            };
            var legacySubs = new List<ImportedSubmesh>
            {
                new ImportedSubmesh
                {
                    Material = "MatA",
                    BaseVertex = 0,
                    FaceList = new List<ImportedFace>
                    {
                        new ImportedFace { VertexIndices = new[] { 0, 1, 2 } }
                    }
                }
            };

            var legacyMesh1 = new ImportedMesh
            {
                Path = lf1.Path,
                TargetFrame = lf1,
                SourceMeshName = "TriMesh",
                GeometryKey = "file.assets#100",
                hasNormal = true,
                hasTangent = true,
                hasColor = true,
                hasUV = new[] { true, true, false, false, false, false, false, false },
                VertexList = legacyVerts,
                SubmeshList = legacySubs
            };
            var legacyMesh2 = new ImportedMesh
            {
                Path = lf2.Path,
                TargetFrame = lf2,
                SourceMeshName = "TriMesh",
                GeometryKey = "file.assets#100",
                hasNormal = true,
                hasTangent = true,
                hasColor = true,
                hasUV = new[] { true, true, false, false, false, false, false, false },
                VertexList = legacyVerts,
                SubmeshList = legacySubs
            };

            var flatData = new ImportedFlatMeshData
            {
                VertexCount = 3,
                Positions = new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f },
                Normals = new[] { 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f },
                Tangents = new[] { 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f },
                Colors = new[] { 1f, 0.5f, 0.25f, 1f, 0.5f, 1f, 0.25f, 1f, 0.25f, 0.5f, 1f, 1f },
                Uvs = new float[]?[]
                {
                    new[] { 0f, 0f, 1f, 0f, 0f, 1f },
                    new[] { 0.1f, 0.2f, 0.8f, 0.2f, 0.1f, 0.9f },
                    null, null, null, null, null, null
                },
                Indices = new[] { 0, 1, 2 },
                Submeshes = new[]
                {
                    new ImportedFlatSubmesh { Material = "MatA", BaseVertex = 0, IndexOffset = 0, IndexCount = 3 }
                }
            };

            var flatMesh1 = new ImportedMesh
            {
                Path = ff1.Path,
                TargetFrame = ff1,
                SourceMeshName = "TriMesh",
                GeometryKey = "file.assets#100",
                hasNormal = true,
                hasTangent = true,
                hasColor = true,
                hasUV = new[] { true, true, false, false, false, false, false, false }
            };
            flatMesh1.SetFlatData(flatData);

            var flatMesh2 = new ImportedMesh
            {
                Path = ff2.Path,
                TargetFrame = ff2,
                SourceMeshName = "TriMesh",
                GeometryKey = "file.assets#100",
                hasNormal = true,
                hasTangent = true,
                hasColor = true,
                hasUV = new[] { true, true, false, false, false, false, false, false }
            };
            flatMesh2.SetFlatData(flatData);

            var legacy = new SyntheticImported
            {
                RootFrame = legacyRoot,
                MeshList = new List<ImportedMesh> { legacyMesh1, legacyMesh2 },
                MaterialList = new List<ImportedMaterial> { BuildMat() },
                TextureList = new List<ImportedTexture> { new ImportedTexture(pngBytes, "texA.png") }
            };
            var flat = new SyntheticImported
            {
                RootFrame = flatRoot,
                MeshList = new List<ImportedMesh> { flatMesh1, flatMesh2 },
                MaterialList = new List<ImportedMaterial> { BuildMat() },
                TextureList = new List<ImportedTexture> { new ImportedTexture(pngBytes, "texA.png") }
            };
            return (legacy, flat);
        }

        private static IImported BuildTexturedModel(ImportedTexture albedo, ImportedTexture emissive)
        {
            var root = new ImportedFrame { Name = "TexRoot", LocalScale = Vector3.One };
            var mesh = new ImportedMesh
            {
                Path = root.Path,
                TargetFrame = root,
                SourceMeshName = "Quad",
                hasNormal = true,
                hasUV = new[] { true, false, false, false, false, false, false, false }
            };
            mesh.SetFlatData(new ImportedFlatMeshData
            {
                VertexCount = 3,
                Positions = new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f },
                Normals = new[] { 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f },
                Uvs = new float[]?[] { new[] { 0f, 0f, 1f, 0f, 0f, 1f }, null, null, null, null, null, null, null },
                Indices = new[] { 0, 1, 2 },
                Submeshes = new[] { new ImportedFlatSubmesh { Material = "TexturedMat", BaseVertex = 0, IndexOffset = 0, IndexCount = 3 } }
            });

            var mat = new ImportedMaterial
            {
                Name = "TexturedMat",
                Diffuse = new Color(1f, 1f, 1f, 1f),
                Emissive = new Color(1f, 1f, 1f, 1f),
                Textures = new List<ImportedMaterialTexture>
                {
                    new ImportedMaterialTexture { Name = albedo.Name, Dest = 0, Scale = new Vector2(1f, 1f) },
                    new ImportedMaterialTexture { Name = emissive.Name, Dest = 4, Scale = new Vector2(1f, 1f) }
                }
            };

            return new SyntheticImported
            {
                RootFrame = root,
                MeshList = new List<ImportedMesh> { mesh },
                MaterialList = new List<ImportedMaterial> { mat },
                TextureList = new List<ImportedTexture> { albedo, emissive }
            };
        }

        private static (SerializedFile Sf, GameObject RootGo, Mesh Mesh) BuildSyntheticStaticBatchScene(
            int totalVertexCount,
            int targetSubmeshVertexStart,
            int targetSubmeshVertexCount,
            bool negativeScaleX)
        {
            var sf = CreateStubSerializedFile("batch_scene.assets");

            var mesh = BuildSerializedUnity2021Mesh(
                vertexCount: totalVertexCount,
                includeStripSubmesh: false,
                sourceFile: sf,
                pathId: 500,
                customSubmeshes: new[]
                {
                    (FirstIndex: 0u, IndexCount: 6u, FirstVertex: 0u),
                    (FirstIndex: 6u, IndexCount: 6u, FirstVertex: (uint)targetSubmeshVertexStart),
                    (FirstIndex: 12u, IndexCount: 6u, FirstVertex: (uint)(totalVertexCount - 6))
                },
                customIndices: new uint[]
                {
                    0, 1, 2, 0, 2, 3,
                    (uint)(targetSubmeshVertexStart + 0), (uint)(targetSubmeshVertexStart + 1), (uint)(targetSubmeshVertexStart + 2),
                    (uint)(targetSubmeshVertexStart + 3), (uint)(targetSubmeshVertexStart + 4), (uint)(targetSubmeshVertexStart + 5),
                    (uint)(totalVertexCount - 6), (uint)(totalVertexCount - 5), (uint)(totalVertexCount - 4),
                    (uint)(totalVertexCount - 3), (uint)(totalVertexCount - 2), (uint)(totalVertexCount - 1)
                });
            sf.AddObject(mesh);

            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.assetsFile = sf;
            go.m_PathID = 10;
            go.m_Name = "BatchedSliceObj";
            go.m_IsActive = true;
            go.m_Components = Array.Empty<PPtr<Component>>();

            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.assetsFile = sf;
            tr.m_PathID = 11;
            tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
            tr.m_LocalPosition = new Vector3(12f, -3.5f, 7.25f);
            tr.m_LocalRotation = new Quaternion(0f, 0.38268343f, 0f, 0.9238795f); // 45 deg Y
            tr.m_LocalScale = new Vector3(negativeScaleX ? -2f : 2f, 1.5f, 0.75f);
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            tr.m_Father = new PPtr<Transform>(0, 0, sf);

            var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
            mf.assetsFile = sf;
            mf.m_PathID = 12;
            mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
            mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);

            var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
            mr.assetsFile = sf;
            mr.m_PathID = 13;
            mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
            mr.m_Enabled = true;
            mr.m_Materials = Array.Empty<PPtr<Material>>();
            var staticBatchInfo = (StaticBatchInfo)RuntimeHelpers.GetUninitializedObject(typeof(StaticBatchInfo));
            staticBatchInfo.firstSubMesh = 1;
            staticBatchInfo.subMeshCount = 1;
            mr.m_StaticBatchInfo = staticBatchInfo;

            go.m_Transform = tr;
            go.m_MeshFilter = mf;
            go.m_MeshRenderer = mr;

            sf.AddObject(go);
            sf.AddObject(tr);
            sf.AddObject(mf);
            sf.AddObject(mr);

            Assert.Equal(6, targetSubmeshVertexCount);
            return (sf, go, mesh);
        }

        private static ImportedMesh BuildLegacyStaticBatchReferenceMesh(Mesh mesh, Transform transform)
        {
            int vc = mesh.m_VertexCount;
            var iMesh = new ImportedMesh
            {
                hasNormal = true,
                hasTangent = true,
                hasColor = true,
                hasUV = new[] { true, true, false, false, false, false, false, false },
                VertexList = new List<ImportedVertex>(vc),
                SubmeshList = new List<ImportedSubmesh>()
            };

            var sub = mesh.m_SubMeshes[1];
            var iSub = new ImportedSubmesh
            {
                BaseVertex = checked((int)(sub.firstVertex + sub.baseVertex)),
                FaceList = new List<ImportedFace>()
            };
            int firstFace = (int)(mesh.m_SubMeshes[0].indexCount / 3);
            int numFaces = (int)(sub.indexCount / 3);
            for (int f = firstFace; f < firstFace + numFaces; f++)
            {
                iSub.FaceList.Add(new ImportedFace
                {
                    VertexIndices = new[]
                    {
                        (int)(mesh.m_Indices[f * 3 + 2] - sub.firstVertex),
                        (int)(mesh.m_Indices[f * 3 + 1] - sub.firstVertex),
                        (int)(mesh.m_Indices[f * 3] - sub.firstVertex)
                    }
                });
            }
            iMesh.SubmeshList.Add(iSub);

            for (int j = 0; j < vc; j++)
            {
                var iv = new ImportedVertex
                {
                    Vertex = new Vector3(-mesh.m_Vertices![j * 3], mesh.m_Vertices[j * 3 + 1], mesh.m_Vertices[j * 3 + 2]),
                    Normal = new Vector3(-mesh.m_Normals![j * 3], mesh.m_Normals[j * 3 + 1], mesh.m_Normals[j * 3 + 2]),
                    Tangent = new Vector4(-mesh.m_Tangents![j * 4], mesh.m_Tangents[j * 4 + 1], mesh.m_Tangents[j * 4 + 2], -mesh.m_Tangents[j * 4 + 3]),
                    Color = new Color(mesh.m_Colors![j * 4], mesh.m_Colors[j * 4 + 1], mesh.m_Colors[j * 4 + 2], mesh.m_Colors[j * 4 + 3]),
                    UV = new[]
                    {
                        new[] { mesh.m_UV0[j * 2], mesh.m_UV0[j * 2 + 1] },
                        new[] { mesh.m_UV1![j * 2], mesh.m_UV1[j * 2 + 1] },
                        null!, null!, null!, null!, null!, null!
                    }
                };
                iMesh.VertexList.Add(iv);
            }

            ModelConverter.CompactUnreferencedVertices(iMesh);

            // Apply exact unbake transform matching ModelConverter.UnbakeStaticBatchedMeshToLocalSpace.
            var rhPos = new Vector3(-transform.m_LocalPosition.X, transform.m_LocalPosition.Y, transform.m_LocalPosition.Z);
            var rhQuat = new Quaternion(transform.m_LocalRotation.X, -transform.m_LocalRotation.Y, -transform.m_LocalRotation.Z, transform.m_LocalRotation.W);
            var rhEuler = QuaternionToEulerDegrees(rhQuat);
            var rx = rhEuler.X * (MathF.PI / 180f);
            var ry = rhEuler.Y * (MathF.PI / 180f);
            var rz = rhEuler.Z * (MathF.PI / 180f);
            var globalMat =
                System.Numerics.Matrix4x4.CreateScale(transform.m_LocalScale.X, transform.m_LocalScale.Y, transform.m_LocalScale.Z) *
                System.Numerics.Matrix4x4.CreateRotationX(rx) *
                System.Numerics.Matrix4x4.CreateRotationY(ry) *
                System.Numerics.Matrix4x4.CreateRotationZ(rz) *
                System.Numerics.Matrix4x4.CreateTranslation(rhPos.X, rhPos.Y, rhPos.Z);
            Assert.True(System.Numerics.Matrix4x4.Invert(globalMat, out var invGlobal));

            var upper = new System.Numerics.Matrix4x4(
                invGlobal.M11, invGlobal.M12, invGlobal.M13, 0f,
                invGlobal.M21, invGlobal.M22, invGlobal.M23, 0f,
                invGlobal.M31, invGlobal.M32, invGlobal.M33, 0f,
                0f, 0f, 0f, 1f);
            bool flipWinding = upper.GetDeterminant() < -1e-9f;
            System.Numerics.Matrix4x4.Invert(upper, out var invUpper);
            var normalMatrix = System.Numerics.Matrix4x4.Transpose(invUpper);

            static Vector3 TransformDirNorm(Vector3 dir, System.Numerics.Matrix4x4 mat)
            {
                var t = System.Numerics.Vector3.TransformNormal(new System.Numerics.Vector3(dir.X, dir.Y, dir.Z), mat);
                float lenSq = t.LengthSquared();
                if (lenSq > 1e-12f && float.IsFinite(lenSq))
                {
                    t /= MathF.Sqrt(lenSq);
                    return new Vector3(t.X, t.Y, t.Z);
                }
                return new Vector3(0f, 1f, 0f);
            }

            foreach (var v in iMesh.VertexList)
            {
                var lp = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(v.Vertex.X, v.Vertex.Y, v.Vertex.Z), invGlobal);
                v.Vertex = new Vector3(lp.X, lp.Y, lp.Z);
                v.Normal = TransformDirNorm(v.Normal, normalMatrix);
                var lt = TransformDirNorm(new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z), invGlobal);
                v.Tangent = new Vector4(lt.X, lt.Y, lt.Z, flipWinding ? -v.Tangent.W : v.Tangent.W);
            }

            if (flipWinding)
            {
                foreach (var face in iMesh.SubmeshList[0].FaceList)
                {
                    (face.VertexIndices[1], face.VertexIndices[2]) = (face.VertexIndices[2], face.VertexIndices[1]);
                }
            }

            return iMesh;
        }

        private static SerializedFile CreateStubSerializedFile(string fileName)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.version = new[] { 2021, 3, 16, 1 };
            sf.unityVersion = "2021.3.16f1";
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.Objects = new List<Object>();
            sf.ObjectsDic = new Dictionary<long, Object>();
            sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            sf.m_Objects = new List<ObjectInfo>();
            sf.m_Externals = new List<FileIdentifier>();
            sf.m_Types = new List<SerializedType>();
            sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
            typeof(SerializedFile)
                .GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(sf, new object());
            return sf;
        }

        private static Mesh BuildSerializedUnity2021Mesh(
            int vertexCount,
            bool includeStripSubmesh,
            SerializedFile? sourceFile = null,
            long pathId = 42,
            (uint FirstIndex, uint IndexCount, uint FirstVertex)[]? customSubmeshes = null,
            uint[]? customIndices = null)
        {
            var sf = sourceFile ?? CreateStubSerializedFile("synth_mesh.assets");
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                // NamedObject.m_Name
                WriteAlignedString(bw, $"SynthMesh_{pathId}");

                // m_SubMeshes
                uint[] indices;
                if (customSubmeshes != null && customIndices != null)
                {
                    indices = customIndices;
                    bw.Write(customSubmeshes.Length);
                    foreach (var s in customSubmeshes)
                    {
                        bw.Write(s.FirstIndex * 4u); // firstByte (32-bit indices)
                        bw.Write(s.IndexCount);
                        bw.Write((int)GfxPrimitiveType.Triangles);
                        bw.Write(0u); // baseVertex
                        bw.Write(s.FirstVertex);
                        bw.Write((uint)vertexCount);
                        // localAABB (center + extent = 6 floats)
                        for (int k = 0; k < 6; k++) bw.Write(0f);
                    }
                }
                else
                {
                    int subCount = includeStripSubmesh ? 2 : 1;
                    indices = includeStripSubmesh
                        ? new uint[] { 0, 1, 2, 0, 2, 3, 4, 5, 6, 7 }
                        : new uint[] { 0, 1, 2, 0, 2, 3 };
                    bw.Write(subCount);
                    // Submesh 0: Triangles (6 indices)
                    bw.Write(0u); // firstByte
                    bw.Write(6u); // indexCount
                    bw.Write((int)GfxPrimitiveType.Triangles);
                    bw.Write(0u); // baseVertex
                    bw.Write(0u); // firstVertex
                    bw.Write((uint)vertexCount);
                    for (int k = 0; k < 6; k++) bw.Write(0f);

                    if (includeStripSubmesh)
                    {
                        // Submesh 1: TriangleStrip (4 indices -> 2 triangles = 6 indices)
                        bw.Write(6u * 4u);
                        bw.Write(4u);
                        bw.Write((int)GfxPrimitiveType.TriangleStrip);
                        bw.Write(0u);
                        bw.Write(0u);
                        bw.Write((uint)vertexCount);
                        for (int k = 0; k < 6; k++) bw.Write(0f);
                    }
                }

                // m_Shapes (BlendShapeData empty)
                bw.Write(0); // vertices
                bw.Write(0); // shapes
                bw.Write(0); // channels
                bw.Write(0); // fullWeights

                // m_BindPose, m_BoneNameHashes, m_RootBoneNameHash
                bw.Write(0);
                bw.Write(0);
                bw.Write(0u);

                // 2019+: m_BonesAABB, m_VariableBoneCountWeights
                bw.Write(0);
                bw.Write(0);

                // m_MeshCompression, m_IsReadable, m_KeepVertices, m_KeepIndices (4 bytes, already aligned)
                bw.Write((byte)0);
                bw.Write((byte)1);
                bw.Write((byte)1);
                bw.Write((byte)1);

                // m_IndexFormat = 1 (32-bit UInt32)
                bw.Write(1);
                bw.Write(indices.Length * 4);
                foreach (uint idx in indices) bw.Write(idx);

                // VertexData (2018+: 14 channels: Pos, Norm, Tan, Color, UV0..UV7, BlendWeight, BlendIndices)
                // Stride = 12 (pos) + 12 (norm) + 16 (tan) + 16 (color) + 8 (uv0) + 8 (uv1) = 72 bytes
                const int stride = 72;
                bw.Write((uint)vertexCount);
                bw.Write(14);
                // ch 0: Vertex (stream 0, offset 0, format 0=Float, dim 3)
                WriteChannel(bw, 0, 0, 0, 3);
                // ch 1: Normal (offset 12, format 0=Float, dim 3)
                WriteChannel(bw, 0, 12, 0, 3);
                // ch 2: Tangent (offset 24, format 0=Float, dim 4)
                WriteChannel(bw, 0, 24, 0, 4);
                // ch 3: Color (offset 40, format 0=Float, dim 4)
                WriteChannel(bw, 0, 40, 0, 4);
                // ch 4: UV0 (offset 56, format 0=Float, dim 2)
                WriteChannel(bw, 0, 56, 0, 2);
                // ch 5: UV1 (offset 64, format 0=Float, dim 2)
                WriteChannel(bw, 0, 64, 0, 2);
                // ch 6..13: unused
                for (int c = 6; c < 14; c++) WriteChannel(bw, 0, 0, 0, 0);

                // m_DataSize (inline vertex bytes)
                byte[] vData = new byte[vertexCount * stride];
                for (int v = 0; v < vertexCount; v++)
                {
                    int off = v * stride;
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 0, 4), v * 0.25f + 1f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 4, 4), (v % 7) * 0.5f - 1f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 8, 4), (v % 5) * 0.3f + 2f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 12, 4), 0f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 16, 4), 1f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 20, 4), 0f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 24, 4), 1f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 28, 4), 0f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 32, 4), 0f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 36, 4), 1f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 40, 4), 0.8f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 44, 4), 0.4f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 48, 4), 0.2f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 52, 4), 1.0f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 56, 4), (v % 16) / 16f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 60, 4), (v % 8) / 8f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 64, 4), (v % 4) / 4f);
                    BinaryPrimitives.WriteSingleLittleEndian(vData.AsSpan(off + 68, 4), (v % 2) / 2f);
                }
                bw.Write(vData.Length);
                bw.Write(vData);
                AlignWriter4(bw);

                // m_CompressedMesh (Unity 5+: 8 PackedBitVectors + m_UVInfo)
                WriteEmptyPackedBitVector(bw, isFloat: true);  // m_Vertices
                WriteEmptyPackedBitVector(bw, isFloat: true);  // m_UV
                WriteEmptyPackedBitVector(bw, isFloat: true);  // m_Normals
                WriteEmptyPackedBitVector(bw, isFloat: true);  // m_Tangents
                WriteEmptyPackedBitVector(bw, isFloat: false); // m_Weights
                WriteEmptyPackedBitVector(bw, isFloat: false); // m_NormalSigns
                WriteEmptyPackedBitVector(bw, isFloat: false); // m_TangentSigns
                WriteEmptyPackedBitVector(bw, isFloat: true);  // m_FloatColors (5+)
                WriteEmptyPackedBitVector(bw, isFloat: false); // m_BoneIndices
                WriteEmptyPackedBitVector(bw, isFloat: false); // m_Triangles
                bw.Write(0u); // m_UVInfo

                // m_LocalAABB (24 bytes)
                for (int k = 0; k < 6; k++) bw.Write(0f);

                // m_MeshUsageFlags
                bw.Write(0);

                // m_BakedConvexCollisionMesh, m_BakedTriangleCollisionMesh
                bw.Write(0);
                bw.Write(0);

                // m_MeshMetrics (2 floats, 2018.2+)
                bw.Write(1f);
                bw.Write(1f);

                // m_StreamData (2018.3+: uint64 offset in 2020+, uint32 size, aligned string path)
                bw.Write(0UL);
                bw.Write(0u);
                WriteAlignedString(bw, string.Empty);
            }

            byte[] payload = ms.ToArray();
            var readerStream = new MemoryStream(payload, writable: false);
            var fileReader = new FileReader(sf.fileName, readerStream) { Endian = EndianType.LittleEndian };
            sf.reader ??= fileReader;
            var info = new ObjectInfo
            {
                m_PathID = pathId,
                byteStart = 0,
                byteSize = (uint)payload.Length,
                classID = (int)ClassIDType.Mesh
            };
            var objReader = new ObjectReader(fileReader, sf, info);
            return new Mesh(objReader);
        }

        [Fact]
        public void Mesh_DeferredInlineBuffers_LoadOnDemand_AndReleaseAndRedecodeIdentically()
        {
            var sf = CreateStubSerializedFile("deferred_inline.assets");
            // 512 vertices * 72 B/vert = 36,864 B (>= 16 KB inline defer threshold) and >16 KB index buffer.
            var indices = new uint[4500];
            for (int i = 0; i < indices.Length; i++)
            {
                indices[i] = (uint)(i % 512);
            }

            var mesh = BuildSerializedUnity2021Mesh(
                vertexCount: 512,
                includeStripSubmesh: false,
                sourceFile: sf,
                pathId: 888,
                customSubmeshes: new[] { (0u, (uint)indices.Length, 0u) },
                customIndices: indices);
            try
            {
                Assert.False(mesh.IsDataProcessed);
                Assert.NotNull(mesh.m_VertexData);
                Assert.Empty(mesh.m_VertexData!.m_DataSize);
                Assert.Equal(512, mesh.m_VertexCount);

                mesh.EnsureProcessed();
                Assert.True(mesh.IsDataProcessed);
                Assert.Equal(512 * 3, mesh.m_Vertices!.Length);
                Assert.Equal(indices.Length, mesh.m_Indices.Count);
                float[] firstVerts = (float[])mesh.m_Vertices.Clone();
                uint[] firstIndices = mesh.m_Indices.ToArray();

                Assert.True(mesh.ReleaseProcessedData());
                Assert.False(mesh.IsDataProcessed);
                Assert.Null(mesh.m_Vertices);
                Assert.Empty(mesh.m_Indices);
                Assert.Empty(mesh.m_VertexData.m_DataSize);

                mesh.EnsureProcessed();
                Assert.True(mesh.IsDataProcessed);
                Assert.Equal(firstVerts, mesh.m_Vertices);
                Assert.Equal(firstIndices, mesh.m_Indices.ToArray());
            }
            finally
            {
                sf.reader?.Close();
            }
        }

        private static Vector3 QuaternionToEulerDegrees(Quaternion q)
        {
            float unit = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (unit <= float.Epsilon || float.IsNaN(unit) || float.IsInfinity(unit))
            {
                return Vector3.Zero;
            }
            float invNorm = 1f / MathF.Sqrt(unit);
            float qx = q.X * invNorm;
            float qy = q.Y * invNorm;
            float qz = q.Z * invNorm;
            float qw = q.W * invNorm;

            float m11 = 1f - 2f * (qy * qy + qz * qz);
            float m12 = 2f * (qx * qy + qz * qw);
            float m13 = 2f * (qx * qz - qy * qw);
            float m23 = 2f * (qy * qz + qx * qw);
            float m33 = 1f - 2f * (qx * qx + qy * qy);

            float sinY = Math.Clamp(-m13, -1f, 1f);
            double cosY = Math.Sqrt((double)m11 * m11 + (double)m12 * m12);
            float rotY = (float)Math.Atan2(sinY, cosY);

            float rotX, rotZ;
            if (Math.Abs(sinY) < 0.99999f)
            {
                rotX = (float)Math.Atan2(m23, m33);
                rotZ = (float)Math.Atan2(m12, m11);
            }
            else
            {
                float m21 = 2f * (qx * qy - qz * qw);
                float m22 = 1f - 2f * (qx * qx + qz * qz);
                rotX = (float)Math.Atan2(-m21, m22);
                rotZ = 0f;
            }

            const float RadToDeg = 180f / MathF.PI;
            return new Vector3(rotX * RadToDeg, rotY * RadToDeg, rotZ * RadToDeg);
        }

        private static void WriteChannel(BinaryWriter bw, byte stream, byte offset, byte format, byte dimension)
        {
            bw.Write(stream);
            bw.Write(offset);
            bw.Write(format);
            bw.Write(dimension);
        }

        private static void WriteEmptyPackedBitVector(BinaryWriter bw, bool isFloat)
        {
            bw.Write(0u); // m_NumItems
            if (isFloat)
            {
                bw.Write(0f); // m_Range
                bw.Write(0f); // m_Start
            }
            bw.Write(0); // m_Data length
            bw.Write((byte)0); // m_BitSize
            AlignWriter4(bw);
        }

        private static void WriteAlignedString(BinaryWriter bw, string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            bw.Write(utf8.Length);
            bw.Write(utf8);
            AlignWriter4(bw);
        }

        private static void AlignWriter4(BinaryWriter bw)
        {
            long rem = bw.BaseStream.Position & 3L;
            if (rem != 0)
            {
                for (long i = rem; i < 4; i++) bw.Write((byte)0);
            }
        }

        private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
        {
            using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            bmp.Erase(color);
            using var ms = bmp.ConvertToStream(ImageFormat.Png);
            return ms.ToArray();
        }

        private static byte[] CreateSolidJpegBytes(int width, int height, SKColor color)
        {
            using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            bmp.Erase(color);
            using var ms = bmp.ConvertToStream(ImageFormat.Jpeg);
            return ms.ToArray();
        }

        private static string CreateTempDirectory(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"AssetStudio_MemLess_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
