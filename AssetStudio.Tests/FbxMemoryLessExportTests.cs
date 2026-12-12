using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio;
using AssetStudio.Interchange;
using SkiaSharp;
using UkooLabs.FbxSharpie;
using UkooLabs.FbxSharpie.Tokens;
using UkooLabs.FbxSharpie.Tokens.ValueArray;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class FbxMemoryLessExportTests
    {
        private sealed class SyntheticImported : IImported
        {
            public ImportedFrame RootFrame { get; set; } = new ImportedFrame();
            public List<ImportedMesh> MeshList { get; set; } = new();
            public List<ImportedMaterial> MaterialList { get; set; } = new();
            public List<ImportedTexture> TextureList { get; set; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
            public List<ImportedMorph> MorphList { get; set; } = new();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void StreamingFbxExporter_FlatAndSpilledMeshes_MatchLegacyVertexListBitExactAndStructurallyValid(bool isAscii)
        {
            string tempDir = CreateTempDirectory($"FbxFlatParity_{(isAscii ? "asc" : "bin")}");
            try
            {
                byte[] pngBytes = CreateSolidPngBytes(16, 16, new SKColor(210, 110, 45, 255));
                using var blobStore = new ExportBinaryBlobStore(tempDir);

                var legacyModel = BuildParityScene(blobStore, pngBytes, MeshStorageMode.Legacy);
                var flatModel = BuildParityScene(blobStore, pngBytes, MeshStorageMode.FlatInMemory);
                var spilledModel = BuildParityScene(blobStore, pngBytes, MeshStorageMode.FlatSpilled);

                string legacyDir = Path.Combine(tempDir, "legacy");
                string flatDir = Path.Combine(tempDir, "flat");
                string spilledDir = Path.Combine(tempDir, "spilled");
                string legacyPath = Path.Combine(legacyDir, "model.fbx");
                string flatPath = Path.Combine(flatDir, "model.fbx");
                string spilledPath = Path.Combine(spilledDir, "model.fbx");

                var legacyExp = new FbxSharpieExporter(legacyPath, 1f, 4, isAscii, is60Fps: false,
                    exportSkins: true, exportAnimations: true, exportBlendShape: true, castToBone: false, boneSize: 10f, exportMeshes: true, writeExportReport: true,
                    axisMetadata: null, deterministicTimestamps: true, useRelativeTexturePaths: true);
                legacyExp.Export(legacyModel, legacyPath);

                var flatExp = new FbxSharpieExporter(flatPath, 1f, 4, isAscii, is60Fps: false,
                    exportSkins: true, exportAnimations: true, exportBlendShape: true, castToBone: false, boneSize: 10f, exportMeshes: true, writeExportReport: true,
                    axisMetadata: null, deterministicTimestamps: true, useRelativeTexturePaths: true);
                flatExp.Export(flatModel, flatPath);

                var spilledExp = new FbxSharpieExporter(spilledPath, 1f, 4, isAscii, is60Fps: false,
                    exportSkins: true, exportAnimations: true, exportBlendShape: true, castToBone: false, boneSize: 10f, exportMeshes: true, writeExportReport: true,
                    axisMetadata: null, deterministicTimestamps: true, useRelativeTexturePaths: true);
                spilledExp.Export(spilledModel, spilledPath);

                Assert.True(legacyExp.LastExportUsedStreamingWriter);
                Assert.True(flatExp.LastExportUsedStreamingWriter);
                Assert.True(spilledExp.LastExportUsedStreamingWriter);

                if (isAscii)
                {
                    Assert.False(string.IsNullOrWhiteSpace(spilledExp.LastTempObjectsPathForTests));
                    Assert.False(File.Exists(spilledExp.LastTempObjectsPathForTests));
                }
                else
                {
                    Assert.Null(spilledExp.LastTempObjectsPathForTests);
                }

                // Exporting FlatData / SpilledFlatData must NEVER materialize legacy VertexList/SubmeshList.
                Assert.NotNull(flatModel.MeshList[0].FlatData);
                Assert.Null(flatModel.MeshList[0].SpilledFlatData);
                Assert.NotNull(spilledModel.MeshList[0].SpilledFlatData);
                Assert.Null(spilledModel.MeshList[0].FlatData);
                Assert.True(spilledModel.TextureList[0].IsDiskBacked);

                // Structural validation via AssetStudio's FbxFormatValidator.
                var legacyVal = FbxFormatValidator.ValidateFile(legacyPath);
                var flatVal = FbxFormatValidator.ValidateFile(flatPath);
                var spilledVal = FbxFormatValidator.ValidateFile(spilledPath);
                Assert.True(legacyVal.IsValid, string.Join("; ", legacyVal.Errors));
                Assert.True(flatVal.IsValid, string.Join("; ", flatVal.Errors));
                Assert.True(spilledVal.IsValid, string.Join("; ", spilledVal.Errors));
                Assert.Equal(legacyVal.GeometryCount, flatVal.GeometryCount);
                Assert.Equal(legacyVal.GeometryCount, spilledVal.GeometryCount);
                Assert.Equal(legacyVal.UvLayerCount, spilledVal.UvLayerCount);
                Assert.Equal(legacyVal.NormalLayerCount, spilledVal.NormalLayerCount);
                Assert.Equal(legacyVal.TangentLayerCount, spilledVal.TangentLayerCount);
                Assert.Equal(legacyVal.BinormalLayerCount, spilledVal.BinormalLayerCount);
                Assert.Equal(legacyVal.ColorLayerCount, spilledVal.ColorLayerCount);
                Assert.Equal(legacyVal.MaterialCount, spilledVal.MaterialCount);
                Assert.Equal(legacyVal.BlendShapeCount, spilledVal.BlendShapeCount);
                Assert.Equal(legacyVal.BlendShapeChannelCount, spilledVal.BlendShapeChannelCount);

                // Byte-identical FBX output and exported texture files across Legacy, FlatInMemory, and FlatSpilled!
                byte[] legacyBytes = File.ReadAllBytes(legacyPath);
                byte[] flatBytes = File.ReadAllBytes(flatPath);
                byte[] spilledBytes = File.ReadAllBytes(spilledPath);
                Assert.Equal(legacyBytes, flatBytes);
                Assert.Equal(legacyBytes, spilledBytes);

                Assert.Equal(pngBytes, File.ReadAllBytes(Path.Combine(legacyDir, "albedo.png")));
                Assert.Equal(pngBytes, File.ReadAllBytes(Path.Combine(flatDir, "albedo.png")));
                Assert.Equal(pngBytes, File.ReadAllBytes(Path.Combine(spilledDir, "albedo.png")));

                // Independent parse via UkooLabs.FbxSharpie verifying exact geometry, UVs, normals, tangents, binormals, colors, materials, and morph deltas.
                var parsedDoc = isAscii ? ReadAsciiInvariant(spilledPath) : FbxIO.ReadBinary(spilledPath);
                var objectsNode = parsedDoc.Nodes.Single(n => n != null && n.Identifier?.Value == "Objects");
                var meshGeo = objectsNode.Nodes.Single(n =>
                    n != null
                    && n.Identifier?.Value == "Geometry"
                    && n.Properties.Length >= 3
                    && n.Properties[2] is StringToken st
                    && st.Value == "Mesh");

                var verts = ReadDoubleArray(FindChild(meshGeo, "Vertices"));
                var polyIdx = ReadIntArray(FindChild(meshGeo, "PolygonVertexIndex"));
                var normals = ReadDoubleArray(FindChild(FindChild(meshGeo, "LayerElementNormal"), "Normals"));
                var uvLayers = meshGeo.Nodes.Where(n => n != null && n.Identifier?.Value == "LayerElementUV").ToArray();
                var tangents = ReadDoubleArray(FindChild(FindChild(meshGeo, "LayerElementTangent"), "Tangents"));
                var binormals = ReadDoubleArray(FindChild(FindChild(meshGeo, "LayerElementBinormal"), "Binormals"));
                var colors = ReadDoubleArray(FindChild(FindChild(meshGeo, "LayerElementColor"), "Colors"));
                var mats = ReadIntArray(FindChild(FindChild(meshGeo, "LayerElementMaterial"), "Materials"));

                Assert.Equal(12, verts.Length); // 4 vertices * 3
                Assert.Equal(0.25, verts[0], 5);
                Assert.Equal(1.25, verts[3], 5);
                Assert.Equal(new[] { 0, 1, ~2, 0, 2, ~3 }, polyIdx);
                Assert.Equal(18, normals.Length); // 6 poly-verts * 3
                Assert.Equal(2, uvLayers.Length);
                Assert.Equal(18, tangents.Length);
                Assert.Equal(18, binormals.Length);
                Assert.Equal(24, colors.Length); // 6 poly-verts * 4
                Assert.Equal(new[] { 0, 1 }, mats);

                // Verify morph delta (+0.25 Y on vertices 2 and 3) was computed cleanly from spilled FlatData without materializing VertexList.
                var shapeGeo = objectsNode.Nodes.Single(n =>
                    n != null
                    && n.Identifier?.Value == "Geometry"
                    && n.Properties.Length >= 3
                    && n.Properties[2] is StringToken st
                    && st.Value == "Shape");
                var shapeIdx = ReadIntArray(FindChild(shapeGeo, "Indexes"));
                var shapeVerts = ReadDoubleArray(FindChild(shapeGeo, "Vertices"));
                Assert.Equal(new[] { 2, 3 }, shapeIdx);
                Assert.Equal(0.0, shapeVerts[0], 5);
                Assert.Equal(0.25, shapeVerts[1], 5);
                Assert.Equal(0.0, shapeVerts[2], 5);
                Assert.Equal(0.0, shapeVerts[3], 5);
                Assert.Equal(0.25, shapeVerts[4], 5);
                Assert.Equal(0.0, shapeVerts[5], 5);

                // Export report must match between legacy and spilled meshes (ignoring timestamp line).
                string NormalizeReport(string p) => string.Join("\n", File.ReadAllLines(p).Where(l => !l.StartsWith("Created at:", StringComparison.Ordinal)));
                Assert.Equal(
                    NormalizeReport(Path.Combine(legacyDir, "model.fbx-export-report.txt")),
                    NormalizeReport(Path.Combine(spilledDir, "model.fbx-export-report.txt")));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void StreamingFbxExporter_ReleaseImportedBuffersAfterEncode_ReleasesPayloadsAndWritesValidReport(bool isAscii)
        {
            string tempDir = CreateTempDirectory($"FbxRelease_{(isAscii ? "asc" : "bin")}");
            try
            {
                byte[] pngBytes = CreateSolidPngBytes(16, 16, new SKColor(60, 180, 120, 255));
                using var blobStore = new ExportBinaryBlobStore(tempDir);
                var model = BuildParityScene(blobStore, pngBytes, MeshStorageMode.FlatSpilled);

                string outPath = Path.Combine(tempDir, "released.fbx");
                var exporter = new FbxSharpieExporter(outPath, 1f, 4, isAscii, is60Fps: false,
                    exportSkins: true, exportAnimations: true, exportBlendShape: true, castToBone: false, boneSize: 10f, exportMeshes: true, writeExportReport: true,
                    axisMetadata: null, deterministicTimestamps: true, useRelativeTexturePaths: true)
                {
                    ReleaseImportedBuffersAfterEncode = true
                };
                exporter.Export(model, outPath);

                var validation = FbxFormatValidator.ValidateFile(outPath);
                Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
                Assert.Equal(1, validation.GeometryCount);
                Assert.Equal(1, validation.BlendShapeCount);

                Assert.False(model.MeshList[0].HasFlatData);
                Assert.False(model.TextureList[0].HasData);

                string report = File.ReadAllText(Path.Combine(tempDir, "released.fbx-export-report.txt"));
                Assert.Contains("Exported meshes: 1", report);
                Assert.Contains("Submesh 0: MatA (1 faces)", report);
                Assert.Contains("Submesh 1: MatB (1 faces)", report);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void StreamingFbxExporter_SkinningAnimationAndFbx7500_ValidatesCleanlyAcrossBinary7400_Binary7500_AndAscii()
        {
            string tempDir = CreateTempDirectory("FbxSkinAnim7500");
            try
            {
                var model = BuildSkinnedAnimatedScene();

                string bin74Path = Path.Combine(tempDir, "rig_7400.fbx");
                string bin75Path = Path.Combine(tempDir, "rig_7500.fbx");
                string ascPath = Path.Combine(tempDir, "rig_ascii.fbx");

                new FbxSharpieExporter(bin74Path, 1f, 4, isAscii: false, is60Fps: false, writeExportReport: false).Export(model, bin74Path);
                new FbxSharpieExporter(bin75Path, 1f, 5, isAscii: false, is60Fps: false, writeExportReport: false).Export(model, bin75Path);
                new FbxSharpieExporter(ascPath, 1f, 4, isAscii: true, is60Fps: false, exportSkins: true, exportAnimations: true, exportBlendShape: true,
                    castToBone: false, boneSize: 10f, exportMeshes: true, writeExportReport: false, axisMetadata: null, deterministicTimestamps: true, useRelativeTexturePaths: true)
                    .Export(model, ascPath);

                var v74 = FbxFormatValidator.ValidateFile(bin74Path);
                var v75 = FbxFormatValidator.ValidateFile(bin75Path);
                var vAsc = FbxFormatValidator.ValidateFile(ascPath);

                Assert.True(v74.IsValid, string.Join("; ", v74.Errors));
                Assert.True(v75.IsValid, string.Join("; ", v75.Errors));
                Assert.True(vAsc.IsValid, string.Join("; ", vAsc.Errors));

                Assert.Equal(7400, v74.Version);
                Assert.Equal(7500, v75.Version);
                Assert.Equal(7400, vAsc.Version);
                Assert.True(v74.HasFooter);
                Assert.True(v75.HasFooter);
                Assert.Equal(1, v74.SkinCount);
                Assert.Equal(2, v74.ClusterCount);
                Assert.Equal(1, v75.SkinCount);
                Assert.Equal(2, v75.ClusterCount);
                Assert.Equal(1, vAsc.SkinCount);
                Assert.Equal(2, vAsc.ClusterCount);
                Assert.Equal(1, v74.AnimStackCount);
                Assert.Equal(v74.AnimCurveCount, v75.AnimCurveCount);
                Assert.Equal(v74.AnimCurveCount, vAsc.AnimCurveCount);

                // Verify duplicate bone-slot weight merge (0.35 + 0.25 = 0.60) in BOTH binary and ASCII via FbxSharpie parser.
                var parsedBin = FbxIO.ReadBinary(bin74Path);
                var parsedAsc = ReadAsciiInvariant(ascPath);
                AssertClusterWeightsMatch(parsedBin, parsedAsc, expectedFirstWeight: 0.60);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Fact]
        public void StreamingFbxExporter_AsciiTempObjectsFile_DeletedCleanlyOnCancellation()
        {
            string tempDir = CreateTempDirectory("FbxAsciiCancel");
            try
            {
                byte[] pngBytes = CreateSolidPngBytes(8, 8, new SKColor(128, 128, 128, 255));
                using var blobStore = new ExportBinaryBlobStore(tempDir);
                var model = BuildParityScene(blobStore, pngBytes, MeshStorageMode.FlatSpilled);

                string outPath = Path.Combine(tempDir, "cancelled.fbx");
                var exporter = new FbxSharpieExporter(outPath, 1f, 4, isAscii: true, is60Fps: false, writeExportReport: false)
                {
                    StageOutputPath = p => p.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase)
                        ? throw new OperationCanceledException("Simulated FBX export cancellation.")
                        : p
                };

                Assert.Throws<OperationCanceledException>(() => exporter.Export(model, outPath));
                Assert.True(exporter.LastExportUsedStreamingWriter);
                Assert.False(string.IsNullOrWhiteSpace(exporter.LastTempObjectsPathForTests));
                Assert.False(File.Exists(exporter.LastTempObjectsPathForTests));
                Assert.False(File.Exists(outPath));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void StreamingFbxExporter_LargeMultiMeshSpilledScene_IsDeterministicWithLowPeakMemoryAndZeroMaterialization(bool isAscii)
        {
            string tempDir = CreateTempDirectory($"FbxLarge_{(isAscii ? "asc" : "bin")}");
            try
            {
                using var blobStore = new ExportBinaryBlobStore(tempDir);
                // 12 meshes * 4,900 vertices (70x70 grid) = 58,800 vertices, 114,264 triangles, normals + 2 UVs + tangents + colors + 2 disk-backed textures.
                var scene = BuildLargeMultiMeshSpilledScene(blobStore, meshCount: 12, gridSide: 70, textureCount: 2, textureBytes: 256 * 1024);

                string out1 = Path.Combine(tempDir, "run1", "large.fbx");
                string out2 = Path.Combine(tempDir, "run2", "large.fbx");

                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

                long memBefore = GC.GetTotalMemory(forceFullCollection: true);
                var gcBefore = GC.GetGCMemoryInfo();
                long lohBefore = gcBefore.GenerationInfo.Length > 3 ? gcBefore.GenerationInfo[3].SizeAfterBytes : 0L;

                var exp1 = new FbxSharpieExporter(out1, 1f, 4, isAscii, is60Fps: false,
                    exportSkins: true, exportAnimations: true, exportBlendShape: true, castToBone: false, boneSize: 10f, exportMeshes: true, writeExportReport: false,
                    axisMetadata: null, deterministicTimestamps: true, useRelativeTexturePaths: true);
                exp1.Export(scene, out1);

                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                long memAfter = GC.GetTotalMemory(forceFullCollection: true);
                var gcAfter = GC.GetGCMemoryInfo();
                long lohAfter = gcAfter.GenerationInfo.Length > 3 ? gcAfter.GenerationInfo[3].SizeAfterBytes : 0L;

                // No mesh may have been materialized into legacy VertexList/SubmeshList, and no texture materialized into byte[].
                for (int i = 0; i < scene.MeshList.Count; i++)
                {
                    Assert.NotNull(scene.MeshList[i].SpilledFlatData);
                    Assert.Null(scene.MeshList[i].FlatData);
                }
                for (int i = 0; i < scene.TextureList.Count; i++)
                {
                    Assert.True(scene.TextureList[i].IsDiskBacked);
                }

                // Retained managed delta and LOH delta must remain tiny (streaming releases everything cleanly).
                long retainedDeltaBytes = memAfter - memBefore;
                long lohDeltaBytes = lohAfter - lohBefore;
                Assert.True(retainedDeltaBytes < 16L * 1024 * 1024,
                    $"Expected retained managed delta < 16 MiB after streaming export, got {retainedDeltaBytes / (1024.0 * 1024.0):F2} MiB.");
                Assert.True(lohDeltaBytes < 16L * 1024 * 1024,
                    $"Expected LOH delta < 16 MiB after streaming export, got {lohDeltaBytes / (1024.0 * 1024.0):F2} MiB.");

                // Second run must be 100% byte-identical (deterministic output).
                var exp2 = new FbxSharpieExporter(out2, 1f, 4, isAscii, is60Fps: false,
                    exportSkins: true, exportAnimations: true, exportBlendShape: true, castToBone: false, boneSize: 10f, exportMeshes: true, writeExportReport: false,
                    axisMetadata: null, deterministicTimestamps: true, useRelativeTexturePaths: true);
                exp2.Export(scene, out2);

                byte[] bytes1 = File.ReadAllBytes(out1);
                byte[] bytes2 = File.ReadAllBytes(out2);
                Assert.Equal(bytes1.Length, bytes2.Length);
                Assert.Equal(bytes1, bytes2);

                var validation = FbxFormatValidator.ValidateFile(out1);
                Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
                Assert.Equal(12, validation.GeometryCount);
                Assert.Equal(24, validation.UvLayerCount);
                Assert.Equal(12, validation.NormalLayerCount);
                Assert.Equal(12, validation.TangentLayerCount);
                Assert.Equal(12, validation.BinormalLayerCount);
                Assert.Equal(12, validation.ColorLayerCount);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private enum MeshStorageMode
        {
            Legacy,
            FlatInMemory,
            FlatSpilled
        }

        private static FbxDocument ReadAsciiInvariant(string path)
        {
            var prevCulture = Thread.CurrentThread.CurrentCulture;
            var prevUiCulture = Thread.CurrentThread.CurrentUICulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
                Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;
                return FbxIO.ReadAscii(path);
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = prevCulture;
                Thread.CurrentThread.CurrentUICulture = prevUiCulture;
            }
        }

        private static FbxNode FindChild(FbxNode parent, string identifier)
        {
            return parent.Nodes.Single(n => n != null && n.Identifier?.Value == identifier);
        }

        private static double[] ReadDoubleArray(FbxNode node)
        {
            Assert.NotEmpty(node.Properties);
            return node.Properties[0] switch
            {
                DoubleArrayToken dat => dat.Values,
                FloatArrayToken fat => fat.Values.Select(v => (double)v).ToArray(),
                IntegerArrayToken iat => iat.Values.Select(v => (double)v).ToArray(),
                LongArrayToken lat => lat.Values.Select(v => (double)v).ToArray(),
                var other => throw new InvalidOperationException($"Unexpected array token type: {other?.GetType().Name}")
            };
        }

        private static int[] ReadIntArray(FbxNode node)
        {
            Assert.NotEmpty(node.Properties);
            return Assert.IsType<IntegerArrayToken>(node.Properties[0]).Values;
        }

        private static void AssertClusterWeightsMatch(FbxDocument binDoc, FbxDocument ascDoc, double expectedFirstWeight)
        {
            static (int[] Indices, double[] Weights)[] ExtractClusters(FbxDocument doc)
            {
                var objects = doc.Nodes.Single(n => n != null && n.Identifier?.Value == "Objects");
                return objects.Nodes
                    .Where(n => n != null
                        && n.Identifier?.Value == "Deformer"
                        && n.Properties.Length >= 3
                        && n.Properties[2] is StringToken st
                        && st.Value == "Cluster")
                    .Select(c => (
                        ReadIntArray(FindChild(c, "Indexes")),
                        ReadDoubleArray(FindChild(c, "Weights"))))
                    .ToArray();
            }

            var binClusters = ExtractClusters(binDoc);
            var ascClusters = ExtractClusters(ascDoc);
            Assert.Equal(binClusters.Length, ascClusters.Length);
            Assert.Equal(2, binClusters.Length);
            Assert.Equal(expectedFirstWeight, binClusters[0].Weights[0], 5);

            for (int c = 0; c < binClusters.Length; c++)
            {
                Assert.Equal(binClusters[c].Indices, ascClusters[c].Indices);
                Assert.Equal(binClusters[c].Weights.Length, ascClusters[c].Weights.Length);
                for (int i = 0; i < binClusters[c].Weights.Length; i++)
                {
                    Assert.Equal(binClusters[c].Weights[i], ascClusters[c].Weights[i], 6);
                }
            }
        }

        private static SyntheticImported BuildParityScene(ExportBinaryBlobStore blobStore, byte[] pngBytes, MeshStorageMode mode)
        {
            var root = new ImportedFrame { Name = "SceneRoot", LocalScale = Vector3.One };
            var meshFrame = new ImportedFrame
            {
                Name = "QuadMesh",
                LocalPosition = new Vector3(1.5f, 2.0f, -0.5f),
                LocalRotation = new Vector3(0f, 15f, 0f),
                LocalScale = Vector3.One
            };
            root.AddChild(meshFrame);

            var positions = new float[]
            {
                0.25f, 0f, 0f,
                1.25f, 0f, 0f,
                1.25f, 1.5f, 0f,
                0.25f, 1.5f, 0f
            };
            var normals = new float[]
            {
                0f, 0f, 1f,
                0f, 0f, 1f,
                0f, 0f, 1f,
                0f, 0f, 1f
            };
            var tangents = new float[]
            {
                1f, 0f, 0f, 1f,
                1f, 0f, 0f, 1f,
                1f, 0f, 0f, -1f,
                1f, 0f, 0f, -1f
            };
            var colors = new float[]
            {
                1f, 0.25f, 0.5f, 1f,
                0.5f, 1f, 0.25f, 1f,
                0.25f, 0.5f, 1f, 0.75f,
                0.8f, 0.8f, 0.8f, 1f
            };
            var uv0 = new float[] { 0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f };
            var uv1 = new float[] { 0.1f, 0.2f, 0.9f, 0.2f, 0.9f, 0.8f, 0.1f, 0.8f };
            var indices = new int[] { 0, 1, 2, 0, 2, 3 };

            var mesh = new ImportedMesh
            {
                Path = meshFrame.Path,
                hasNormal = true,
                hasTangent = true,
                hasColor = true,
                hasUV = new[] { true, true, false, false, false, false, false, false }
            };

            if (mode == MeshStorageMode.Legacy)
            {
                var verts = new List<ImportedVertex>(4);
                for (int i = 0; i < 4; i++)
                {
                    var uv = new float[8][];
                    uv[0] = new[] { uv0[i * 2], uv0[i * 2 + 1] };
                    uv[1] = new[] { uv1[i * 2], uv1[i * 2 + 1] };
                    verts.Add(new ImportedVertex
                    {
                        Vertex = new Vector3(positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]),
                        Normal = new Vector3(normals[i * 3], normals[i * 3 + 1], normals[i * 3 + 2]),
                        Tangent = new Vector4(tangents[i * 4], tangents[i * 4 + 1], tangents[i * 4 + 2], tangents[i * 4 + 3]),
                        Color = new Color(colors[i * 4], colors[i * 4 + 1], colors[i * 4 + 2], colors[i * 4 + 3]),
                        UV = uv
                    });
                }
                mesh.VertexList = verts;
                mesh.SubmeshList = new List<ImportedSubmesh>
                {
                    new() { Material = "MatA", BaseVertex = 0, FaceList = new List<ImportedFace> { new() { VertexIndices = new[] { 0, 1, 2 } } } },
                    new() { Material = "MatB", BaseVertex = 0, FaceList = new List<ImportedFace> { new() { VertexIndices = new[] { 0, 2, 3 } } } }
                };
            }
            else
            {
                var flat = new ImportedFlatMeshData
                {
                    VertexCount = 4,
                    Positions = positions,
                    Normals = normals,
                    Tangents = tangents,
                    Colors = colors,
                    Uvs = new float[]?[] { uv0, uv1, null, null, null, null, null, null },
                    Indices = indices,
                    Submeshes = new[]
                    {
                        new ImportedFlatSubmesh { Material = "MatA", BaseVertex = 0, IndexOffset = 0, IndexCount = 3 },
                        new ImportedFlatSubmesh { Material = "MatB", BaseVertex = 0, IndexOffset = 3, IndexCount = 3 }
                    }
                };
                if (mode == MeshStorageMode.FlatInMemory)
                {
                    mesh.SetFlatData(flat);
                }
                else
                {
                    mesh.SetSpilledFlatData(ImportedSpilledFlatMesh.Spill(blobStore, flat));
                }
            }

            ImportedTexture tex;
            if (mode == MeshStorageMode.FlatSpilled)
            {
                var (off, len) = blobStore.Append(pngBytes);
                tex = new ImportedTexture(blobStore, off, len, "albedo.png");
            }
            else
            {
                tex = new ImportedTexture((byte[])pngBytes.Clone(), "albedo.png");
            }

            var morph = new ImportedMorph
            {
                Path = meshFrame.Path,
                Channels = new List<ImportedMorphChannel>
                {
                    new()
                    {
                        Name = "LiftTop",
                        KeyframeList = new List<ImportedMorphKeyframe>
                        {
                            new()
                            {
                                Weight = 100f,
                                hasNormals = true,
                                VertexList = new List<ImportedMorphVertex>
                                {
                                    new() { Index = 2, Vertex = new ImportedVertex { Vertex = new Vector3(1.25f, 1.75f, 0f), Normal = new Vector3(0f, 0f, 1f) } },
                                    new() { Index = 3, Vertex = new ImportedVertex { Vertex = new Vector3(0.25f, 1.75f, 0f), Normal = new Vector3(0f, 0f, 1f) } }
                                }
                            }
                        }
                    }
                }
            };

            return new SyntheticImported
            {
                RootFrame = root,
                MeshList = new List<ImportedMesh> { mesh },
                MaterialList = new List<ImportedMaterial>
                {
                    new()
                    {
                        Name = "MatA",
                        Diffuse = new Color(0.9f, 0.3f, 0.2f, 1f),
                        Shininess = 32f,
                        Textures = new List<ImportedMaterialTexture>
                        {
                            new() { Name = "albedo.png", Dest = 0, Scale = new Vector2(1f, 1f) }
                        }
                    },
                    new()
                    {
                        Name = "MatB",
                        Diffuse = new Color(0.2f, 0.5f, 0.9f, 1f),
                        Shininess = 16f,
                        Textures = new List<ImportedMaterialTexture>()
                    }
                },
                TextureList = new List<ImportedTexture> { tex },
                MorphList = new List<ImportedMorph> { morph }
            };
        }

        private static SyntheticImported BuildSkinnedAnimatedScene()
        {
            var root = new ImportedFrame { Name = "RigRoot", LocalScale = Vector3.One };
            var bone0 = new ImportedFrame { Name = "Bone0", LocalPosition = Vector3.Zero, LocalScale = Vector3.One };
            var bone1 = new ImportedFrame { Name = "Bone1", LocalPosition = new Vector3(0f, 1f, 0f), LocalScale = Vector3.One };
            var meshFrame = new ImportedFrame { Name = "SkinnedBody", LocalScale = Vector3.One };
            root.AddChild(bone0);
            bone0.AddChild(bone1);
            root.AddChild(meshFrame);

            var verts = new List<ImportedVertex>
            {
                new()
                {
                    Vertex = new Vector3(0f, 0f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    UV = new[] { new[] { 0f, 0f }, null!, null!, null!, null!, null!, null!, null! },
                    BoneIndices = new[] { 0, 1, 0 },
                    Weights = new[] { 0.35f, 0.40f, 0.25f } // duplicate bone 0 merges -> 0.60
                },
                new()
                {
                    Vertex = new Vector3(1f, 0f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    UV = new[] { new[] { 1f, 0f }, null!, null!, null!, null!, null!, null!, null! },
                    BoneIndices = new[] { 0, 1 },
                    Weights = new[] { 0.50f, 0.50f }
                },
                new()
                {
                    Vertex = new Vector3(0f, 1f, 0f),
                    Normal = new Vector3(0f, 0f, 1f),
                    UV = new[] { new[] { 0f, 1f }, null!, null!, null!, null!, null!, null!, null! },
                    BoneIndices = new[] { 1 },
                    Weights = new[] { 1.0f }
                }
            };

            var idMat = new Matrix4x4(new[]
            {
                1f, 0f, 0f, 0f,
                0f, 1f, 0f, 0f,
                0f, 0f, 1f, 0f,
                0f, 0f, 0f, 1f
            });
            var bone1Bind = new Matrix4x4(new[]
            {
                1f, 0f, 0f, 0f,
                0f, 1f, 0f, -1f,
                0f, 0f, 1f, 0f,
                0f, 0f, 0f, 1f
            });

            var mesh = new ImportedMesh
            {
                Path = meshFrame.Path,
                hasNormal = true,
                hasUV = new[] { true, false, false, false, false, false, false, false },
                VertexList = verts,
                SubmeshList = new List<ImportedSubmesh>
                {
                    new() { Material = "RigMat", FaceList = new List<ImportedFace> { new() { VertexIndices = new[] { 0, 1, 2 } } } }
                },
                BoneList = new List<ImportedBone>
                {
                    new() { Path = bone0.Path, Matrix = idMat },
                    new() { Path = bone1.Path, Matrix = bone1Bind }
                }
            };

            var anim = new ImportedKeyframedAnimation
            {
                Name = "WaveClip",
                SampleRate = 30f,
                TrackList = new List<ImportedAnimationKeyframedTrack>
                {
                    new()
                    {
                        Path = bone1.Path,
                        Rotations = new List<ImportedKeyframe<Vector3>>
                        {
                            new(0.0f, Vector3.Zero),
                            new(0.5f, new Vector3(0f, 0f, 45f), isStepped: true),
                            new(1.0f, Vector3.Zero)
                        },
                        Visibilities = new List<ImportedKeyframe<float>>
                        {
                            new(0.0f, 1f, isStepped: true),
                            new(0.5f, 0f, isStepped: true)
                        }
                    }
                }
            };

            return new SyntheticImported
            {
                RootFrame = root,
                MeshList = new List<ImportedMesh> { mesh },
                MaterialList = new List<ImportedMaterial>
                {
                    new() { Name = "RigMat", Diffuse = new Color(0.8f, 0.8f, 0.8f, 1f) }
                },
                AnimationList = new List<ImportedKeyframedAnimation> { anim }
            };
        }

        private static SyntheticImported BuildLargeMultiMeshSpilledScene(ExportBinaryBlobStore store, int meshCount, int gridSide, int textureCount, int textureBytes)
        {
            var root = new ImportedFrame { Name = "LargeSceneRoot", LocalScale = Vector3.One };
            var imported = new SyntheticImported { RootFrame = root };

            for (int t = 0; t < textureCount; t++)
            {
                var payload = new byte[textureBytes];
                for (int i = 0; i < payload.Length; i++)
                    payload[i] = (byte)((i * 29 + t * 13) & 0xFF);
                var (off, len) = store.Append(payload);
                imported.TextureList.Add(new ImportedTexture(store, off, len, $"large_tex_{t}.png"));
                imported.MaterialList.Add(new ImportedMaterial
                {
                    Name = $"LargeMat_{t}",
                    Diffuse = new Color(0.75f, 0.75f, 0.75f, 1f),
                    Textures = new List<ImportedMaterialTexture>
                    {
                        new() { Name = $"large_tex_{t}.png", Dest = 0, Scale = new Vector2(1f, 1f) }
                    }
                });
            }

            int vCount = gridSide * gridSide;
            int idxCount = (gridSide - 1) * (gridSide - 1) * 6;
            for (int m = 0; m < meshCount; m++)
            {
                var frame = new ImportedFrame
                {
                    Name = $"Tile_{m}",
                    LocalPosition = new Vector3(m * 12f, 0f, 0f),
                    LocalScale = Vector3.One
                };
                root.AddChild(frame);

                var pos = new float[vCount * 3];
                var nrm = new float[vCount * 3];
                var tan = new float[vCount * 4];
                var col = new float[vCount * 4];
                var uv0 = new float[vCount * 2];
                var uv1 = new float[vCount * 2];
                for (int y = 0; y < gridSide; y++)
                {
                    for (int x = 0; x < gridSide; x++)
                    {
                        int v = y * gridSide + x;
                        pos[v * 3] = x * 0.1f;
                        pos[v * 3 + 1] = MathF.Sin((x + y + m) * 0.15f);
                        pos[v * 3 + 2] = y * 0.1f;
                        nrm[v * 3 + 1] = 1f;
                        tan[v * 4] = 1f;
                        tan[v * 4 + 3] = 1f;
                        col[v * 4] = 1f; col[v * 4 + 1] = 0.9f; col[v * 4 + 2] = 0.8f; col[v * 4 + 3] = 1f;
                        uv0[v * 2] = (float)x / gridSide; uv0[v * 2 + 1] = (float)y / gridSide;
                        uv1[v * 2] = (float)x / gridSide * 0.5f; uv1[v * 2 + 1] = (float)y / gridSide * 0.5f;
                    }
                }

                var indices = new int[idxCount];
                int p = 0;
                for (int y = 0; y < gridSide - 1; y++)
                {
                    for (int x = 0; x < gridSide - 1; x++)
                    {
                        int v00 = y * gridSide + x;
                        int v10 = v00 + 1;
                        int v01 = v00 + gridSide;
                        int v11 = v01 + 1;
                        indices[p++] = v00; indices[p++] = v10; indices[p++] = v11;
                        indices[p++] = v00; indices[p++] = v11; indices[p++] = v01;
                    }
                }

                var flat = new ImportedFlatMeshData
                {
                    VertexCount = vCount,
                    Positions = pos,
                    Normals = nrm,
                    Tangents = tan,
                    Colors = col,
                    Uvs = new float[]?[] { uv0, uv1, null, null, null, null, null, null },
                    Indices = indices,
                    Submeshes = new[]
                    {
                        new ImportedFlatSubmesh
                        {
                            Material = $"LargeMat_{m % textureCount}",
                            BaseVertex = 0,
                            IndexOffset = 0,
                            IndexCount = idxCount
                        }
                    }
                };
                var mesh = new ImportedMesh
                {
                    Path = frame.Path,
                    hasNormal = true,
                    hasTangent = true,
                    hasColor = true,
                    hasUV = new[] { true, true, false, false, false, false, false, false }
                };
                mesh.SetSpilledFlatData(ImportedSpilledFlatMesh.Spill(store, flat));
                imported.MeshList.Add(mesh);
            }

            return imported;
        }

        private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
        {
            using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            bitmap.Erase(color);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private static string CreateTempDirectory(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"as_fbx_memless_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
