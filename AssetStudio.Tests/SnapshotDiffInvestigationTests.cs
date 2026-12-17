#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Indexing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class SnapshotDiffInvestigationTests
    {
        // =====================================================================
        // 1. Structural Diff (Material, MonoBehaviour, Shader, TypeTree, PPtr)
        // =====================================================================

        [Fact]
        public void StructuralDiff_MaterialMonoBehaviourShaderAndTypeTree_DetectsFieldPathsAndResolvedPPtrs()
        {
            using var temp = new TempDir();

            var mbTypeTree = BuildMonoBehaviourTypeTree();
            byte[] v1Bytes = BuildSyntheticSerializedFile(new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexA", 4, 4, FillSolidRgba(4, 4, 100, 120, 140, 255))),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexB", 4, 4, FillSolidRgba(4, 4, 200, 50, 60, 255))),
                new SyntheticObj(20, (int)ClassIDType.Material, EncodeMaterial(
                    "HeroMat",
                    renderQueue: 2000,
                    texEnvs: new[] { ("_MainTex", 0, 10L) },
                    floats: new[] { ("_Metallic", 0.25f), ("_Smoothness", 0.5f) },
                    colors: new[] { ("_Color", new Color(1f, 1f, 1f, 1f)) })),
                new SyntheticObj(30, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourFields("HeroStats", targetPathId: 10L, health: 100, speed: 5.5f), mbTypeTree)
            });

            byte[] v2Bytes = BuildSyntheticSerializedFile(new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexA", 4, 4, FillSolidRgba(4, 4, 100, 120, 140, 255))),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexB", 4, 4, FillSolidRgba(4, 4, 200, 50, 60, 255))),
                new SyntheticObj(20, (int)ClassIDType.Material, EncodeMaterial(
                    "HeroMat",
                    renderQueue: 2450,
                    texEnvs: new[] { ("_MainTex", 0, 11L), ("_BumpMap", 0, 10L) },
                    floats: new[] { ("_Metallic", 0.85f) },
                    colors: new[] { ("_Color", new Color(0.5f, 0.25f, 0.1f, 1f)) })),
                new SyntheticObj(30, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourFields("HeroStats", targetPathId: 11L, health: 150, speed: 5.5f), mbTypeTree)
            });

            string p1 = Path.Combine(temp.Root, "v1.assets");
            string p2 = Path.Combine(temp.Root, "v2.assets");
            File.WriteAllBytes(p1, v1Bytes);
            File.WriteAllBytes(p2, v2Bytes);

            using var m1 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            using var m2 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            m1.LoadFiles(p1);
            m2.LoadFiles(p2);

            var mat1 = Assert.IsType<Material>(m1.assetsFileList[0].Objects.Single(o => o.m_PathID == 20));
            var mat2 = Assert.IsType<Material>(m2.assetsFileList[0].Objects.Single(o => o.m_PathID == 20));

            var matDiff = AssetSemanticDiffService.DiffObjectsStructurally(mat1, mat2);
            Assert.True(matDiff.HasChanges);
            Assert.Contains(matDiff.Entries, e => e.Path == "m_CustomRenderQueue" && e.BeforeValue == "2000" && e.AfterValue == "2450");
            Assert.Contains(matDiff.Entries, e => e.Path == "m_SavedProperties.m_Floats._Metallic" && e.ChangeKind == SemanticFieldChangeKind.Modified);
            Assert.Contains(matDiff.Entries, e => e.Path == "m_SavedProperties.m_Floats._Smoothness" && e.ChangeKind == SemanticFieldChangeKind.Removed);
            Assert.Contains(matDiff.Entries, e => e.Path == "m_SavedProperties.m_Colors._Color" && e.ChangeKind == SemanticFieldChangeKind.Modified);
            var mainTexDelta = Assert.Single(matDiff.Entries, e => e.Path == "m_SavedProperties.m_TexEnvs._MainTex.m_Texture");
            Assert.True(mainTexDelta.IsPPtr);
            Assert.Contains("TexA", mainTexDelta.BeforeValue!, StringComparison.Ordinal);
            Assert.Contains("TexB", mainTexDelta.AfterValue!, StringComparison.Ordinal);
            Assert.Contains(matDiff.Entries, e => e.Path == "m_SavedProperties.m_TexEnvs._BumpMap.m_Texture" && e.ChangeKind == SemanticFieldChangeKind.Added);

            var sameMatDiff = AssetSemanticDiffService.DiffObjectsStructurally(mat1, mat1);
            Assert.False(sameMatDiff.HasChanges);
            Assert.Empty(sameMatDiff.Entries);

            var mb1 = Assert.IsType<MonoBehaviour>(m1.assetsFileList[0].Objects.Single(o => o.m_PathID == 30));
            var mb2 = Assert.IsType<MonoBehaviour>(m2.assetsFileList[0].Objects.Single(o => o.m_PathID == 30));
            var mbDiff = AssetSemanticDiffService.DiffObjectsStructurally(mb1, mb2);
            Assert.True(mbDiff.HasChanges);
            Assert.Contains(mbDiff.Entries, e => e.Path == "m_Health" && e.BeforeValue == "100" && e.AfterValue == "150");
            var pptrField = Assert.Single(mbDiff.Entries, e => e.Path == "m_Icon");
            Assert.True(pptrField.IsPPtr);
            Assert.Contains("TexA", pptrField.BeforeValue!, StringComparison.Ordinal);
            Assert.Contains("TexB", pptrField.AfterValue!, StringComparison.Ordinal);
            Assert.DoesNotContain(mbDiff.Entries, e => e.Path == "m_Speed");

            // Real Unity 6000.5 fixture Shader structural diff (Fixture_Unlit vs Standard)
            using var realMgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            realMgr.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
            var shaders = realMgr.assetsFileList[0].Objects.OfType<Shader>().OrderBy(s => s.DisplayName, StringComparer.Ordinal).ToList();
            Assert.True(shaders.Count >= 2);
            var shaderStructDiff = AssetSemanticDiffService.DiffObjectsStructurally(shaders[0], shaders[1]);
            Assert.True(shaderStructDiff.HasChanges);
            Assert.Contains(shaderStructDiff.Entries, e => e.Path == "DisplayName");
            Assert.False(AssetSemanticDiffService.DiffObjectsStructurally(shaders[0], shaders[0]).HasChanges);
        }

        // =====================================================================
        // 2. Textual Diff (TextAsset, Shader, Serialized JSON, Streaming Myers)
        // =====================================================================

        [Fact]
        public void TextualDiff_TextAssetShaderSerializedJsonAndLargeLinearSpaceMyers_ProducesValidUnifiedDiff()
        {
            using var temp = new TempDir();
            string f1 = Path.Combine(temp.Root, "t1.assets");
            string f2 = Path.Combine(temp.Root, "t2.assets");
            File.WriteAllBytes(f1, SyntheticSerializedFile.BuildTextAssets(
                new[] { (1L, "Config", "line1\nline2\nline3\nline4\nline5") }, out _));
            File.WriteAllBytes(f2, SyntheticSerializedFile.BuildTextAssets(
                new[] { (1L, "Config", "line1\nline2_modified\nline3\nline3b_inserted\nline4") }, out _));

            using var m1 = new AssetsManager { LazyLoading = false };
            using var m2 = new AssetsManager { LazyLoading = false };
            m1.LoadFiles(f1);
            m2.LoadFiles(f2);

            var ta1 = Assert.IsType<TextAsset>(m1.assetsFileList[0].Objects.Single());
            var ta2 = Assert.IsType<TextAsset>(m2.assetsFileList[0].Objects.Single());
            var textDiff = AssetSemanticDiffService.DiffTextAssets(ta1, ta2);

            Assert.True(textDiff.HasChanges);
            Assert.Equal("TextAsset", textDiff.MediaKind);
            Assert.Equal(2, textDiff.AddedLines);
            Assert.Equal(2, textDiff.RemovedLines);
            Assert.Equal(3, textDiff.UnchangedLines);
            string unified = textDiff.FormatUnifiedDiff();
            Assert.Contains("--- a/", unified, StringComparison.Ordinal);
            Assert.Contains("+++ b/", unified, StringComparison.Ordinal);
            Assert.Contains("@@ -", unified, StringComparison.Ordinal);
            Assert.Contains("-line2", unified, StringComparison.Ordinal);
            Assert.Contains("+line2_modified", unified, StringComparison.Ordinal);
            Assert.Contains("+line3b_inserted", unified, StringComparison.Ordinal);
            Assert.Contains("-line5", unified, StringComparison.Ordinal);

            // Real Shader disassembly textual diff + Serialized JSON diff
            using var realMgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            realMgr.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
            var shaders = realMgr.assetsFileList[0].Objects.OfType<Shader>().OrderBy(s => s.DisplayName, StringComparer.Ordinal).ToList();
            Assert.True(shaders.Count >= 2);
            var shaderTextDiff = AssetSemanticDiffService.DiffShaders(shaders[0], shaders[1]);
            Assert.True(shaderTextDiff.HasChanges);
            Assert.Equal("Shader", shaderTextDiff.MediaKind);
            Assert.NotEmpty(shaderTextDiff.Hunks);

            var jsonDiff = AssetSemanticDiffService.DiffSerializedJson(shaders[0], shaders[1]);
            Assert.True(jsonDiff.HasChanges);
            Assert.Equal("SerializedJson", jsonDiff.MediaKind);

            // Large 10,000-line streaming Myers linear-space diff (zero line caps)
            var baseSb = new StringBuilder(160_000);
            var targetSb = new StringBuilder(160_000);
            for (int i = 0; i < 10_000; i++)
            {
                baseSb.Append("row_").Append(i).AppendLine("_value");
                if (i == 2500 || i == 7500)
                {
                    targetSb.Append("row_").Append(i).AppendLine("_UPDATED");
                }
                else if (i == 5000)
                {
                    targetSb.Append("row_").Append(i).AppendLine("_value");
                    targetSb.AppendLine("inserted_middle_row");
                }
                else
                {
                    targetSb.Append("row_").Append(i).AppendLine("_value");
                }
            }

            var largeDiff = AssetSemanticDiffService.DiffText(baseSb.ToString(), targetSb.ToString(), "large_v1.txt", "large_v2.txt");
            Assert.Equal(10_000, largeDiff.BaselineLineCount);
            Assert.Equal(10_001, largeDiff.TargetLineCount);
            Assert.Equal(3, largeDiff.AddedLines);
            Assert.Equal(2, largeDiff.RemovedLines);
            Assert.Equal(9_998, largeDiff.UnchangedLines);
            Assert.Equal(3, largeDiff.Hunks.Count);
        }

        // =====================================================================
        // 3. Reference Graph Diff (Added / Removed / Retargeted + Group Impact)
        // =====================================================================

        [Fact]
        public void ReferenceGraphDiff_DetectsAddedRemovedRetargetedEdgesAndAffectedGroupSummaries()
        {
            using var temp = new TempDir();
            string v1Dir = Path.Combine(temp.Root, "v1");
            string v2Dir = Path.Combine(temp.Root, "v2");
            Directory.CreateDirectory(v1Dir);
            Directory.CreateDirectory(v2Dir);

            byte[] v1Assets = BuildSyntheticSerializedFile(new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexA", 2, 2, FillSolidRgba(2, 2, 10, 20, 30, 255))),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexB", 2, 2, FillSolidRgba(2, 2, 40, 50, 60, 255))),
                new SyntheticObj(12, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexBump", 2, 2, FillSolidRgba(2, 2, 128, 128, 255, 255))),
                new SyntheticObj(13, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexEmit", 2, 2, FillSolidRgba(2, 2, 255, 200, 0, 255))),
                new SyntheticObj(20, (int)ClassIDType.Material, EncodeMaterial(
                    "HeroMat", 2000,
                    texEnvs: new[] { ("_MainTex", 0, 10L), ("_BumpMap", 0, 12L) },
                    floats: Array.Empty<(string, float)>(),
                    colors: Array.Empty<(string, Color)>())),
                new SyntheticObj(30, (int)ClassIDType.GameObject, EncodeGameObject("HeroRoot", new[] { 31L })),
                new SyntheticObj(31, (int)ClassIDType.MeshRenderer, EncodeMinimalMeshRenderer(30L, new[] { 20L }))
            });

            byte[] v2Assets = BuildSyntheticSerializedFile(new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexA", 2, 2, FillSolidRgba(2, 2, 10, 20, 30, 255))),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexB", 2, 2, FillSolidRgba(2, 2, 40, 50, 60, 255))),
                new SyntheticObj(12, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexBump", 2, 2, FillSolidRgba(2, 2, 128, 128, 255, 255))),
                new SyntheticObj(13, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexEmit", 2, 2, FillSolidRgba(2, 2, 255, 200, 0, 255))),
                new SyntheticObj(20, (int)ClassIDType.Material, EncodeMaterial(
                    "HeroMat", 2000,
                    texEnvs: new[] { ("_MainTex", 0, 11L), ("_EmissionMap", 0, 13L) },
                    floats: Array.Empty<(string, float)>(),
                    colors: Array.Empty<(string, Color)>())),
                new SyntheticObj(30, (int)ClassIDType.GameObject, EncodeGameObject("HeroRoot", new[] { 31L })),
                new SyntheticObj(31, (int)ClassIDType.MeshRenderer, EncodeMinimalMeshRenderer(30L, new[] { 20L }))
            });

            string v1Path = Path.Combine(v1Dir, "scene.assets");
            string v2Path = Path.Combine(v2Dir, "scene.assets");
            File.WriteAllBytes(v1Path, v1Assets);
            File.WriteAllBytes(v2Path, v2Assets);

            using var m1 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            using var m2 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            m1.LoadFiles(v1Path);
            m2.LoadFiles(v2Path);

            var g1 = AssetDependencyGraph.Build(m1.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = v1Dir });
            var g2 = AssetDependencyGraph.Build(m2.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = v2Dir });

            var diff = AssetSemanticDiffService.DiffReferenceGraphs(g1, g2);
            Assert.True(diff.HasChanges);
            Assert.Equal(1, diff.RetargetedEdgeCount);
            Assert.Equal(1, diff.RemovedEdgeCount);
            Assert.Equal(1, diff.AddedEdgeCount);

            var retargeted = Assert.Single(diff.OutgoingDeltas, d => d.ChangeKind == ReferenceDeltaKind.Retargeted);
            Assert.Equal("_MainTex", retargeted.RelationLabel);
            Assert.Equal("scene.assets#10", retargeted.BaselineTargetKey);
            Assert.Equal("scene.assets#11", retargeted.TargetTargetKey);

            var removed = Assert.Single(diff.OutgoingDeltas, d => d.ChangeKind == ReferenceDeltaKind.Removed);
            Assert.Equal("_BumpMap", removed.RelationLabel);

            var added = Assert.Single(diff.OutgoingDeltas, d => d.ChangeKind == ReferenceDeltaKind.Added);
            Assert.Equal("_EmissionMap", added.RelationLabel);

            Assert.Equal(3, diff.IncomingDeltas.Count);
            Assert.NotEmpty(diff.AffectedGroups);
        }

        // =====================================================================
        // 4. Visual & Media Diff: Texture2D, Mesh (Lazy Release), AnimationClip
        // =====================================================================

        [Fact]
        public void TextureVisualDiff_ComputesExactRgbaMetricsPsnrBoundingBoxHighlightAndReleasesBuffers()
        {
            using var temp = new TempDir();
            byte[] pixelsA = FillSolidRgba(16, 16, 100, 120, 140, 255);
            byte[] pixelsB = (byte[])pixelsA.Clone();

            // Mutate exact 4x3 rectangle: x in [2..5], y in [4..6] -> 12 pixels, R+50, G-20
            for (int y = 4; y <= 6; y++)
            {
                for (int x = 2; x <= 5; x++)
                {
                    int idx = (y * 16 + x) * 4;
                    pixelsB[idx] = 150;     // R (+50)
                    pixelsB[idx + 1] = 100; // G (-20)
                }
            }

            string f1 = Path.Combine(temp.Root, "tex_a.assets");
            string f2 = Path.Combine(temp.Root, "tex_b.assets");
            string f3 = Path.Combine(temp.Root, "tex_small.assets");
            File.WriteAllBytes(f1, BuildSyntheticSerializedFile(new[] { new SyntheticObj(1, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexA", 16, 16, pixelsA)) }));
            File.WriteAllBytes(f2, BuildSyntheticSerializedFile(new[] { new SyntheticObj(1, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexB", 16, 16, pixelsB)) }));
            File.WriteAllBytes(f3, BuildSyntheticSerializedFile(new[] { new SyntheticObj(1, (int)ClassIDType.Texture2D, EncodeRgba32Texture("TexSmall", 8, 8, FillSolidRgba(8, 8, 100, 120, 140, 255))) }));

            using var mgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            mgr.LoadFiles(f1, f2, f3);

            var allTex = mgr.assetsFileList.SelectMany(static sf => sf.Objects).OfType<Texture2D>().ToList();
            var texA = Assert.Single(allTex, static t => t.m_Name == "TexA");
            var texB = Assert.Single(allTex, static t => t.m_Name == "TexB");
            var texSmall = Assert.Single(allTex, static t => t.m_Name == "TexSmall");

            // Identical texture -> 0 error, +Infinity PSNR
            var same = AssetSemanticDiffService.DiffTextures(texA, texA);
            Assert.True(same.DecodedSuccessfully);
            Assert.True(same.IsPixelIdentical);
            Assert.False(same.HasVisualDifferences);
            Assert.Equal(0, same.ChangedPixels);
            Assert.Equal(0.0, same.MeanAbsoluteError);
            Assert.True(double.IsPositiveInfinity(same.PsnrDb));
            Assert.Null(same.ChangedBounds);
            Assert.True(same.DecodedBuffersReleased);

            // Known 12-pixel mutation + highlight buffer
            var diff = AssetSemanticDiffService.DiffTextures(texA, texB, includeDiffHighlightBuffer: true);
            Assert.True(diff.DecodedSuccessfully);
            Assert.True(diff.HasVisualDifferences);
            Assert.Equal(256, diff.TotalPixels);
            Assert.Equal(12, diff.ChangedPixels);
            Assert.InRange(diff.ChangedPixelPercent, 4.68, 4.69);
            Assert.Equal((byte)50, diff.Red.MaxDelta);
            Assert.Equal(12, diff.Red.ChangedPixels);
            Assert.Equal((byte)20, diff.Green.MaxDelta);
            Assert.Equal(12, diff.Green.ChangedPixels);
            Assert.Equal((byte)0, diff.Blue.MaxDelta);
            Assert.Equal((byte)0, diff.Alpha.MaxDelta);
            Assert.Equal((byte)50, diff.MaxChannelDelta);
            Assert.True(double.IsFinite(diff.PsnrDb) && diff.PsnrDb > 20.0);
            Assert.NotNull(diff.ChangedBounds);
            Assert.Equal(new TextureDiffBoundingBox(2, 4, 5, 6), diff.ChangedBounds);
            Assert.NotNull(diff.DiffHighlightRgba);
            Assert.Equal(16 * 16 * 4, diff.DiffHighlightRgba!.Length);
            Assert.True(diff.DecodedBuffersReleased);

            // Dimension mismatch handled gracefully
            var dimMismatch = AssetSemanticDiffService.DiffTextures(texA, texSmall);
            Assert.True(dimMismatch.DecodedSuccessfully);
            Assert.False(dimMismatch.DimensionsMatch);
            Assert.True(dimMismatch.HasVisualDifferences);
            Assert.Equal(256 - 64, dimMismatch.ChangedPixels);
            Assert.True(dimMismatch.DecodedBuffersReleased);

            // Real Unity 6000.5 fixture compressed Texture2D
            using var realMgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            realMgr.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
            var realTex = realMgr.assetsFileList[0].Objects.OfType<Texture2D>().First(t => t.m_Width > 0 && t.m_Height > 0);
            var realTexDiff = AssetSemanticDiffService.DiffTextures(realTex, realTex);
            Assert.True(realTexDiff.DecodedSuccessfully);
            Assert.True(realTexDiff.IsPixelIdentical);
            Assert.True(realTexDiff.DecodedBuffersReleased);
        }

        [Fact]
        public void MeshSemanticDiff_RealFixtureLazyMesh_DetectsTopologyAttributeBoundsAndRestoresReleaseProcessedData()
        {
            bool previousLazy = Mesh.LazyLoadMeshData;
            Mesh.LazyLoadMeshData = true;
            try
            {
                string fixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
                using var m1 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
                using var m2 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
                m1.LoadFiles(fixture);
                m2.LoadFiles(fixture);

                var mesh1 = m1.assetsFileList[0].Objects.OfType<Mesh>().First(m => (m.m_VertexCount > 0 || (m.m_VertexData?.m_VertexCount ?? 0) > 0) && m.CanReleaseProcessedData);
                var mesh2 = m2.assetsFileList[0].Objects.OfType<Mesh>().First(m => m.m_PathID == mesh1.m_PathID);

                Assert.False(mesh1.IsDataProcessed);
                Assert.False(mesh2.IsDataProcessed);

                var retained = AssetSemanticDiffService.DiffMeshes(mesh1, mesh2, releaseProcessedDataAfterDiff: false);
                Assert.False(retained.HasChanges);
                Assert.True(retained.BaselineVertexCount > 0);
                Assert.False(retained.BaselineProcessedDataReleased);
                Assert.False(retained.TargetProcessedDataReleased);
                Assert.True(mesh1.IsDataProcessed);
                Assert.True(mesh2.IsDataProcessed);

                var identical = AssetSemanticDiffService.DiffMeshes(mesh1, mesh2, releaseProcessedDataAfterDiff: true);
                Assert.False(identical.HasChanges);
                Assert.True(identical.BaselineVertexCount > 0);
                Assert.True(identical.BaselineIndexCount > 0);
                Assert.True(identical.BaselineProcessedDataReleased);
                Assert.True(identical.TargetProcessedDataReleased);
                Assert.False(mesh1.IsDataProcessed);
                Assert.False(mesh2.IsDataProcessed);

                // Mutate mesh2 after processing to prove topology/vertex/bounds/attribute delta detection
                mesh2.EnsureProcessed();
                Assert.NotNull(mesh2.m_Vertices);
                mesh2.m_Vertices![0] += 2.5f;
                mesh2.m_Normals = null;
                if (mesh2.m_SubMeshes is { Length: > 0 })
                {
                    mesh2.m_SubMeshes[0].indexCount += 3;
                }

                var mutated = AssetSemanticDiffService.DiffMeshes(mesh1, mesh2, releaseProcessedDataAfterDiff: true);
                Assert.True(mutated.HasChanges);
                Assert.True(mutated.MaxVertexPositionDelta >= 2.49);
                Assert.Contains("Normal", mutated.RemovedAttributes);
                Assert.NotEmpty(mutated.SubMeshDeltas);
                Assert.True(mutated.BaselineProcessedDataReleased);
                Assert.True(mutated.TargetProcessedDataReleased);
                Assert.False(mesh1.IsDataProcessed);
                Assert.False(mesh2.IsDataProcessed);
            }
            finally
            {
                Mesh.LazyLoadMeshData = previousLazy;
            }
        }

        [Fact]
        public void AnimationClipSemanticDiff_RealFixture_DiffsDurationSampleRateLoopAndCurvesWithoutMaterializingDenseKeyframes()
        {
            string fixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            using var m1 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            using var m2 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            m1.LoadFiles(fixture);
            m2.LoadFiles(fixture);

            var clip1 = Assert.Single(m1.assetsFileList[0].Objects.OfType<AnimationClip>());
            var clip2 = Assert.Single(m2.assetsFileList[0].Objects.OfType<AnimationClip>());

            var same = AssetSemanticDiffService.DiffAnimationClips(clip1, clip2);
            Assert.False(same.HasChanges);
            Assert.False(same.MaterializedDenseKeyframes);
            Assert.Equal(60f, same.BaselineSampleRate);
            Assert.True(same.BaselineDuration > 0f);
            Assert.True(same.BaselineTotalCurveCount > 0);

            // Modify clip2 metadata and bindings
            clip2.m_SampleRate = 30f;
            clip2.m_MuscleClip!.m_StopTime += 0.5f;
            clip2.m_MuscleClip.m_LoopTime = !clip2.m_MuscleClip.m_LoopTime;
            var extraBindings = clip2.m_ClipBindingConstant!.genericBindings.ToList();
            extraBindings.Add(new GenericBinding
            {
                path = 0x12345678u,
                attribute = 3u,
                typeID = ClassIDType.Transform
            });
            clip2.m_ClipBindingConstant.genericBindings = extraBindings.ToArray();

            var diff = AssetSemanticDiffService.DiffAnimationClips(clip1, clip2);
            Assert.True(diff.HasChanges);
            Assert.False(diff.MaterializedDenseKeyframes);
            Assert.InRange(diff.DurationDelta, 0.49f, 0.51f);
            Assert.Contains(diff.MetadataDeltas, d => d.Path == "m_SampleRate");
            Assert.Contains(diff.MetadataDeltas, d => d.Path == "m_LoopTime");
            Assert.Contains(diff.CurveDeltas, c => c.ChangeKind == SemanticFieldChangeKind.Added && c.PropertyName == "m_LocalScale");
        }

        [Fact]
        public void AnimationClipSemanticDiff_InPlaceSampleAndEventMutations_DetectedWithoutMaterializingDenseKeyframes()
        {
            string fixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            using var m1 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            using var m2 = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            m1.LoadFiles(fixture);
            m2.LoadFiles(fixture);

            var clip1 = Assert.Single(m1.assetsFileList[0].Objects.OfType<AnimationClip>());
            var clip2 = Assert.Single(m2.assetsFileList[0].Objects.OfType<AnimationClip>());

            Assert.False(AssetSemanticDiffService.CompareAssetObjects(clip1, clip2).IsSemanticallyModified);

            // Mutate one raw sample element in-place while keeping duration, sample rate, bindings, and counts identical
            var muscle2 = clip2.m_MuscleClip?.m_Clip;
            Assert.NotNull(muscle2);
            Action restoreSample;
            if (muscle2!.m_StreamedClip?.data is { Length: > 0 } streamed)
            {
                uint prev = streamed[0];
                streamed[0] = prev ^ 0x00010001u;
                restoreSample = () => streamed[0] = prev;
            }
            else if (muscle2.m_DenseClip?.m_SampleArray is { Length: > 0 } dense)
            {
                float prev = dense[0];
                dense[0] = prev + 1.25f;
                restoreSample = () => dense[0] = prev;
            }
            else if (muscle2.m_ConstantClip?.data is { Length: > 0 } constant)
            {
                float prev = constant[0];
                constant[0] = prev + 1.25f;
                restoreSample = () => constant[0] = prev;
            }
            else
            {
                throw new InvalidOperationException("Fixture AnimationClip had no raw sample buffer to mutate.");
            }

            try
            {
                var sampleDiff = AssetSemanticDiffService.DiffAnimationClips(clip1, clip2);
                Assert.True(sampleDiff.HasChanges);
                Assert.False(sampleDiff.MaterializedDenseKeyframes);
                Assert.Empty(sampleDiff.CurveDeltas);
                Assert.Contains(sampleDiff.MetadataDeltas, d => d.Path == "CurveSamples.Sha256");
                Assert.True(AssetSemanticDiffService.CompareAssetObjects(clip1, clip2).IsSemanticallyModified);
            }
            finally
            {
                restoreSample();
            }

            // Mutate m_Events content while keeping m_Events.Length equal (1 vs 1)
            var ev1 = (AnimationEvent)RuntimeHelpers.GetUninitializedObject(typeof(AnimationEvent));
            ev1.time = 0.25f;
            ev1.functionName = "OnFootstep";
            ev1.data = "left";
            ev1.intParameter = 1;

            var ev2 = (AnimationEvent)RuntimeHelpers.GetUninitializedObject(typeof(AnimationEvent));
            ev2.time = 0.50f;
            ev2.functionName = "OnFootstep";
            ev2.data = "right";
            ev2.intParameter = 2;

            clip1.m_Events = new[] { ev1 };
            clip2.m_Events = new[] { ev2 };

            var eventDiff = AssetSemanticDiffService.DiffAnimationClips(clip1, clip2);
            Assert.True(eventDiff.HasChanges);
            Assert.False(eventDiff.MaterializedDenseKeyframes);
            Assert.Contains(eventDiff.MetadataDeltas, d => d.Path == "m_Events.ContentSha256");
            Assert.DoesNotContain(eventDiff.MetadataDeltas, d => d.Path == "m_Events.Length");
            Assert.True(AssetSemanticDiffService.CompareAssetObjects(clip1, clip2).IsSemanticallyModified);
        }

        [Fact]
        public void SemanticDiff_CancellationAndCrossPlatformPathSanitization_PropagatesCancellationAndSanitizesDrivePaths()
        {
            using var temp = new TempDir();
            string baseDir = Path.Combine(temp.Root, "v1");
            string targetDir = Path.Combine(temp.Root, "v2");
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(targetDir);
            File.WriteAllBytes(Path.Combine(baseDir, "a.assets"), SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Doc", "a") }, out _));
            File.WriteAllBytes(Path.Combine(targetDir, "a.assets"), SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Doc", "b") }, out _));

            var snapBase = PortableBuildSnapshotBuilder.CreateFromDirectory(baseDir, new PortableSnapshotOptions { IncludeContentHashes = true });
            var snapTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir, new PortableSnapshotOptions { IncludeContentHashes = true });

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.ThrowsAny<OperationCanceledException>(() =>
                AssetSemanticDiffService.CompareSnapshotsWithRoots(
                    snapBase,
                    baseDir,
                    snapTarget,
                    targetDir,
                    options: new SemanticBuildDiffOptions { IncludeReferenceGraphDiff = true },
                    ct: cts.Token));

            Assert.ThrowsAny<OperationCanceledException>(() =>
                AssetSemanticDiffService.TryBuildAndDiffReferenceGraphs(
                    snapBase,
                    baseDir,
                    snapTarget,
                    targetDir,
                    cts.Token));

            // Sequential graph load succeeds cleanly when not cancelled
            var graphDiff = AssetSemanticDiffService.TryBuildAndDiffReferenceGraphs(
                snapBase,
                baseDir,
                snapTarget,
                targetDir,
                CancellationToken.None);
            Assert.NotNull(graphDiff);
            Assert.False(graphDiff!.HasChanges);

            Assert.Equal("build_v1", AssetSemanticDiffService.SanitizeReportLabel("C:/work/project/build_v1"));
            Assert.Equal("build_v2", AssetSemanticDiffService.SanitizeReportLabel(@"D:\builds\release\build_v2\"));
            var textDiff = AssetSemanticDiffService.DiffText("a", "b", "C:/work/v1/config.json", "C:/work/v2/config.json");
            Assert.Equal("config.json", textDiff.BaselineLabel);
            Assert.Equal("config.json", textDiff.TargetLabel);
        }

        // =====================================================================
        // 5. Repackaged-Identical Content NOT Falsely Marked Semantically Modified + Exports
        // =====================================================================

        [Fact]
        public void CompareBuilds_Lz4VsLzmaRealBundles_RepackagedContentIsNotSemanticallyModifiedAndExportsDeterministically()
        {
            using var temp = new TempDir();
            string baseDir = Path.Combine(temp.Root, "build_lz4");
            string targetDir = Path.Combine(temp.Root, "build_lzma");
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(targetDir);

            File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), Path.Combine(baseDir, "fixture"));
            File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture"), Path.Combine(targetDir, "fixture"));

            var fixedUtc = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
            var opts = new SemanticBuildDiffOptions
            {
                IncludeReferenceGraphDiff = true,
                GeneratedUtcOverride = fixedUtc
            };

            var reportA = AssetSemanticDiffService.CompareBuilds(baseDir, targetDir, "build-lz4", "build-lzma", opts);
            var reportB = AssetSemanticDiffService.CompareBuilds(baseDir, targetDir, "build-lz4", "build-lzma", opts);

            Assert.Equal(0, reportA.SemanticallyModifiedCount);
            Assert.True(reportA.RepackagedIdenticalCount > 0);
            Assert.All(reportA.AssetDiffs, a => Assert.False(a.IsSemanticallyModified));
            Assert.NotNull(reportA.ReferenceGraphDiff);
            Assert.False(reportA.ReferenceGraphDiff!.HasChanges);

            // Deterministic JSON, CSV, and Markdown exports without absolute paths
            string jsonA = AssetSemanticDiffService.ToJson(reportA);
            string jsonB = AssetSemanticDiffService.ToJson(reportB);
            string csvA = AssetSemanticDiffService.ToCsv(reportA);
            string csvB = AssetSemanticDiffService.ToCsv(reportB);
            string mdA = AssetSemanticDiffService.ToMarkdown(reportA);
            string mdB = AssetSemanticDiffService.ToMarkdown(reportB);

            Assert.Equal(jsonA, jsonB);
            Assert.Equal(csvA, csvB);
            Assert.Equal(mdA, mdB);

            Assert.DoesNotContain(baseDir, jsonA, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(targetDir, jsonA, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(baseDir, csvA, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(baseDir, mdA, StringComparison.OrdinalIgnoreCase);

            string outJson = Path.Combine(temp.Root, "semantic.json");
            string outCsv = Path.Combine(temp.Root, "semantic.csv");
            string outMd = Path.Combine(temp.Root, "semantic.md");
            AssetSemanticDiffService.ExportJson(reportA, outJson);
            AssetSemanticDiffService.ExportCsv(reportA, outCsv);
            AssetSemanticDiffService.ExportMarkdown(reportA, outMd);

            Assert.False(HasUtf8Bom(File.ReadAllBytes(outJson)));
            Assert.False(HasUtf8Bom(File.ReadAllBytes(outCsv)));
            Assert.False(HasUtf8Bom(File.ReadAllBytes(outMd)));
            using var parsed = JsonDocument.Parse(File.ReadAllBytes(outJson));
            Assert.Equal(0, parsed.RootElement.GetProperty("SemanticallyModifiedCount").GetInt32());
        }

        // =====================================================================
        // 6. Streaming Content-Hash & Structural Duplicate Detector
        // =====================================================================

        [Fact]
        public void DuplicateDetector_ExactWithResSAndStructuralSignatures_ReportsWastedBytesSpreadAndNoCaps()
        {
            using var temp = new TempDir();
            string packA = Path.Combine(temp.Root, "pack_a");
            string packB = Path.Combine(temp.Root, "pack_b");
            Directory.CreateDirectory(packA);
            Directory.CreateDirectory(packB);

            foreach (var name in new[] { "sharedassets0.assets", "sharedassets0.assets.resS", "sharedassets0.resource" })
            {
                string src = UnityFixtureCorpus.File("6000.5/player-mono/" + name);
                File.Copy(src, Path.Combine(packA, name));
                File.Copy(src, Path.Combine(packB, name));
            }

            // Add two structurally identical TextAssets (same length) with DIFFERENT content bytes
            File.WriteAllBytes(Path.Combine(packA, "notes_a.assets"), SyntheticSerializedFile.BuildTextAssets(
                new[] { (1L, "NoteA", "PAYLOAD_1111") }, out _));
            File.WriteAllBytes(Path.Combine(packB, "notes_b.assets"), SyntheticSerializedFile.BuildTextAssets(
                new[] { (2L, "NoteB", "PAYLOAD_2222") }, out _));

            var dirReport = AssetDuplicateDetector.DetectFromDirectory(temp.Root);
            Assert.True(dirReport.TotalAssetsInspected > 0);
            Assert.True(dirReport.ExactDuplicateGroupCount > 0);
            Assert.True(dirReport.TotalExactWastedBytes > 0);
            Assert.Contains(dirReport.ExactGroups, g => g.DistinctContainerCount == 2 && g.AssetType == ClassIDType.Texture2D && g.CanonicalRepresentative.ExternalStreamedByteSize > 0);

            // Different-content TextAssets must NOT appear as exact duplicates, MUST appear as structural duplicates
            Assert.DoesNotContain(dirReport.ExactGroups, g => g.Members.Any(m => m.Name == "NoteA") && g.Members.Any(m => m.Name == "NoteB"));
            Assert.Contains(dirReport.StructuralGroups, g =>
                g.HasDifferentContentHashes
                && g.Members.Any(m => m.Name == "NoteA")
                && g.Members.Any(m => m.Name == "NoteB"));

            // Snapshot-backed reuse matches and supports > 5,500 assets with zero artificial cap
            var snap = PortableBuildSnapshotBuilder.CreateFromDirectory(temp.Root, new PortableSnapshotOptions { IncludeContentHashes = true });
            var snapReport = AssetDuplicateDetector.DetectFromSnapshot(snap);
            Assert.Equal(dirReport.ExactDuplicateGroupCount, snapReport.ExactDuplicateGroupCount);
            Assert.Equal(dirReport.TotalExactWastedBytes, snapReport.TotalExactWastedBytes);

            var largeAssets = new List<PortableSnapshotAssetEntry>(5_500);
            for (int i = 0; i < 5_500; i++)
            {
                largeAssets.Add(new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = $"pack_{i % 10}/data.assets",
                    SerializedFileName = $"data_{i % 10}.assets",
                    PathId = i + 1,
                    Type = ClassIDType.TextAsset,
                    Name = $"Blob_{i}",
                    ByteSize = 512,
                    StructuralFingerprint = new string('a', 64),
                    ContentHash = new string('b', 64)
                });
            }
            var largeSnap = PortableBuildSnapshotBuilder.Create(
                Enumerable.Range(0, 10).Select(i => new PortableSnapshotFileEntry { RelativePath = $"pack_{i}/data.assets", FileSize = 1024, ObjectCount = 550 }),
                largeAssets,
                includesContentHashes: true);
            var largeDup = AssetDuplicateDetector.DetectFromSnapshot(largeSnap);
            var hugeGroup = Assert.Single(largeDup.ExactGroups);
            Assert.Equal(5_500, hugeGroup.MemberCount);
            Assert.Equal(5_499L * 512L, hugeGroup.WastedBytes);
            Assert.Equal(10, hugeGroup.DistinctContainerCount);

            // Deterministic exports without local absolute path leakage
            string json = AssetDuplicateDetector.ToJson(dirReport);
            string csv = AssetDuplicateDetector.ToCsv(dirReport);
            string md = AssetDuplicateDetector.ToMarkdown(dirReport);
            Assert.DoesNotContain(temp.Root, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(temp.Root, csv, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(temp.Root, md, StringComparison.OrdinalIgnoreCase);
        }

        // =====================================================================
        // 7. Compound Index Queries (GlobalProjectQueryService + SQLite Cache)
        // =====================================================================

        [Fact]
        public void GlobalProjectQueryService_ExtendedCompoundGrammar_SupportsContainerSizeHashUsesUsedByAndNegations()
        {
            using var temp = new TempDir();
            string cacheDir = Path.Combine(temp.Root, "cache");
            string projDir = Path.Combine(temp.Root, "proj");
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(projDir);

            string file0 = Path.Combine(projDir, "shared0.assets");
            string file1 = Path.Combine(projDir, "shared1.assets");
            File.WriteAllBytes(file0, BuildSyntheticSerializedFile(new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeRgba32Texture("Hero_Albedo", 4, 4, FillSolidRgba(4, 4, 255, 0, 0, 255))),
                new SyntheticObj(20, (int)ClassIDType.Material, EncodeMaterial("Hero_Mat", 2000, new[] { ("_MainTex", 0, 10L) }, Array.Empty<(string, float)>(), Array.Empty<(string, Color)>()))
            }));
            File.WriteAllBytes(file1, SyntheticSerializedFile.BuildTextAssets(new[] { (30L, "QuestLog", "hello") }, out _));

            using var mgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            mgr.LoadFiles(file0, file1);
            var graph = AssetDependencyGraph.Build(mgr.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = projDir });
            var snap = PortableBuildSnapshotBuilder.CreateFromDirectory(projDir, new PortableSnapshotOptions { IncludeContentHashes = true });

            var index = new ProjectIndex();
            string texUid = "shared0.assets#h#10";
            string matUid = "shared0.assets#h#20";
            string txtUid = "shared1.assets#h#30";
            string uiTexUid = "shared0.assets#h#40";
            string shaderUid = "shared1.assets#h#50";

            index.AddRecord("shared0.assets", file0, 10, "Hero_Albedo", ClassIDType.Texture2D, "assets/tex/hero_albedo.png", 0, 4096, customUniqueId: texUid);
            index.AddRecord("shared0.assets", file0, 20, "Hero_Mat", ClassIDType.Material, "assets/mat/hero.mat", 0, 1024, customUniqueId: matUid);
            index.AddRecord("shared1.assets", file1, 30, "QuestLog", ClassIDType.TextAsset, "assets/ui/quest.txt", 0, 256, customUniqueId: txtUid);
            index.AddRecord("shared0.assets", file0, 40, "Legacy_Icon", ClassIDType.Texture2D, "assets/ui/legacy_icon.png", 0, 8192, customUniqueId: uiTexUid);
            index.AddRecord("shared1.assets", file1, 50, "CustomLit", ClassIDType.Shader, "assets/shaders/lit.shader", 0, 2048, customUniqueId: shaderUid);

            // container: and -container:
            var byContainer = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "container:assets/ui -container:legacy" }, index);
            Assert.Equal(txtUid, Assert.Single(byContainer.Hits).AssetUniqueId);

            // size:>, size:>=, size:<, size:<= with byte and KiB suffixes
            var sizeRange = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "size:>=1KB size:<8KB -type:Shader" }, index);
            Assert.Equal(2, sizeRange.Hits.Count);
            Assert.Contains(sizeRange.Hits, h => h.AssetUniqueId == texUid);
            Assert.Contains(sizeRange.Hits, h => h.AssetUniqueId == matUid);

            var smallOnly = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "size:<=512" }, index);
            Assert.Equal(txtUid, Assert.Single(smallOnly.Hits).AssetUniqueId);

            // -file: and -type:
            var negFileAndType = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "-file:shared1 -type:Material size:>5000" }, index);
            Assert.Equal(uiTexUid, Assert.Single(negFileAndType.Hits).AssetUniqueId);

            // hash: via PortableBuildSnapshot
            var texSnap = snap.Assets.Single(a => a.PathId == 10);
            Assert.False(string.IsNullOrEmpty(texSnap.ContentHash));
            var byHash = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery
                {
                    QueryText = $"hash:{texSnap.ContentHash![..12]}",
                    SnapshotForContentHashes = snap
                },
                index);
            var hashHit = Assert.Single(byHash.Hits);
            Assert.Equal(texUid, hashHit.AssetUniqueId);
            Assert.Equal("Hash", hashHit.MatchReason);

            // uses:<term> and usedby:<term> via AssetDependencyGraph
            var usesHeroAlbedo = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "uses:Hero_Albedo", DependencyGraph = graph }, index);
            Assert.Equal(matUid, Assert.Single(usesHeroAlbedo.Hits).AssetUniqueId);

            var usedByHeroMat = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "usedby:Hero_Mat", DependencyGraph = graph }, index);
            Assert.Equal(texUid, Assert.Single(usedByHeroMat.Hits).AssetUniqueId);

            // uses:<term> and usedby:<term> via SQLiteProjectIndexCache
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var scan = ProjectScanner.ScanFolder(projDir);
            string sig = cache.GetFolderSignature(scan);
            var handles = index.GetHandles().ToList();
            Assert.True(cache.SaveIndexCache(projDir, sig, scan, "2022.3.20f1", handles, markIndexingCompleted: true));

            var rels = new SemanticAssetRelations();
            rels.MaterialTextures.Add(new SemanticMaterialTextureRelation(matUid, matUid, "_MainTex", 0, texUid, 0, 10, true, true));
            rels.MaterialCaches.Add(new SemanticMaterialCacheEntry(matUid, "Hero_Mat", string.Empty, texUid, "_MainTex", shaderName: "CustomLit", textureSlotCount: 1));
            using (var session = cache.BeginSemanticStagingSession(projDir, sig))
            {
                session.FlushBatch(rels, clearBatch: false);
                Assert.True(session.Commit());
            }

            var sqliteUses = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "uses:Hero_Albedo" }, index, assetsManager: null, sqliteCache: cache, folderPath: projDir, signature: sig);
            Assert.Equal(matUid, Assert.Single(sqliteUses.Hits).AssetUniqueId);

            var sqliteUsesShader = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "uses:CustomLit" }, index, assetsManager: null, sqliteCache: cache, folderPath: projDir, signature: sig);
            Assert.Equal(matUid, Assert.Single(sqliteUsesShader.Hits).AssetUniqueId);

            var sqliteUsedBy = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "usedby:Hero_Mat" }, index, assetsManager: null, sqliteCache: cache, folderPath: projDir, signature: sig);
            Assert.Equal(texUid, Assert.Single(sqliteUsedBy.Hits).AssetUniqueId);

            // UnlimitedResults removes artificial 5000 cap
            var bigIndex = new ProjectIndex();
            for (int i = 1; i <= 5_200; i++)
            {
                bigIndex.AddRecord("bulk.assets", "/bulk.assets", i, $"Item_{i}", ClassIDType.TextAsset, "assets/bulk", 0, 64);
            }
            var unlimited = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "type:TextAsset", UnlimitedResults = true }, bigIndex);
            Assert.Equal(5_200, unlimited.Hits.Count);
            Assert.False(unlimited.IsTruncated);
        }

        [Fact]
        public void GlobalProjectQueryService_HashQuery_DisambiguatesMultiFolderCollisionsAndComputesLazyStreamedAssets()
        {
            using var temp = new TempDir();

            // A) Multi-folder collision: same filename and PathID across pack_a and pack_b with different payloads
            string multiRoot = Path.Combine(temp.Root, "multi");
            string packA = Path.Combine(multiRoot, "pack_a");
            string packB = Path.Combine(multiRoot, "pack_b");
            Directory.CreateDirectory(packA);
            Directory.CreateDirectory(packB);

            string fileA = Path.Combine(packA, "shared.assets");
            string fileB = Path.Combine(packB, "shared.assets");
            File.WriteAllBytes(fileA, SyntheticSerializedFile.BuildTextAssets(new[] { (10L, "Doc", "PAYLOAD_ALPHA_0001") }, out _));
            File.WriteAllBytes(fileB, SyntheticSerializedFile.BuildTextAssets(new[] { (10L, "Doc", "PAYLOAD_BETA_9999") }, out _));

            var multiSnap = PortableBuildSnapshotBuilder.CreateFromDirectory(multiRoot, new PortableSnapshotOptions { IncludeContentHashes = true });
            var snapA = Assert.Single(multiSnap.Assets, a => a.RelativeFilePath.Contains("pack_a", StringComparison.OrdinalIgnoreCase));
            var snapB = Assert.Single(multiSnap.Assets, a => a.RelativeFilePath.Contains("pack_b", StringComparison.OrdinalIgnoreCase));
            Assert.NotEqual(snapA.ContentHash, snapB.ContentHash);

            var multiIndex = new ProjectIndex();
            string uidA = "pack_a/shared.assets#10";
            string uidB = "pack_b/shared.assets#10";
            multiIndex.AddRecord("shared.assets", fileA, 10, "Doc", ClassIDType.TextAsset, "assets/a/doc.txt", 0, 64, customUniqueId: uidA);
            multiIndex.AddRecord("shared.assets", fileB, 10, "Doc", ClassIDType.TextAsset, "assets/b/doc.txt", 0, 64, customUniqueId: uidB);

            var hitA = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = $"hash:{snapA.ContentHash![..16]}", SnapshotForContentHashes = multiSnap },
                multiIndex);
            Assert.Equal(uidA, Assert.Single(hitA.Hits).AssetUniqueId);

            var hitB = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = $"hash:{snapB.ContentHash![..16]}", SnapshotForContentHashes = multiSnap },
                multiIndex);
            Assert.Equal(uidB, Assert.Single(hitB.Hits).AssetUniqueId);

            // B) Lazy-mode streamed Texture2D (.resS) without precomputed snapshot or hash dictionary
            string playerDir = Path.Combine(temp.Root, "player_lazy");
            Directory.CreateDirectory(playerDir);
            foreach (var name in new[] { "sharedassets0.assets", "sharedassets0.assets.resS", "sharedassets0.resource" })
            {
                File.Copy(UnityFixtureCorpus.File("6000.5/player-mono/" + name), Path.Combine(playerDir, name));
            }

            string sharedAssetsPath = Path.Combine(playerDir, "sharedassets0.assets");
            long targetPathId;
            string expectedHash;
            using (var eagerMgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false })
            {
                eagerMgr.LoadFiles(sharedAssetsPath);
                var sf = eagerMgr.assetsFileList[0];
                var streamedTex = sf.Objects.OfType<Texture2D>()
                    .First(t => t.m_StreamData is { size: > 0 } && !string.IsNullOrEmpty(t.m_StreamData.path));
                targetPathId = streamedTex.m_PathID;
                var info = sf.ObjectInfoDic[targetPathId];
                expectedHash = AssetDuplicateDetector.ComputeStreamingAssetSha256(sf, info, streamedTex, out long extBytes)!;
                Assert.True(extBytes > 0);
                Assert.False(string.IsNullOrEmpty(expectedHash));
            }

            using var lazyMgr = new AssetsManager { LazyLoading = true, AutoLoadExternalDependencies = false };
            lazyMgr.LoadFiles(sharedAssetsPath);
            Assert.False(lazyMgr.assetsFileList[0].TryGetObject(targetPathId, out _));

            var lazyHashResult = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = $"hash:{expectedHash[..16]}" },
                lazyMgr.ProjectIndex,
                lazyMgr);
            Assert.Contains(lazyHashResult.Hits, h =>
                h.PathId == targetPathId
                && h.AssetType == ClassIDType.Texture2D
                && h.MatchReason == "Hash");
        }

        // =====================================================================
        // 8. AssetProvenanceExplainer (Origin, .resS Range, Chains, Impact, Exports)
        // =====================================================================

        [Fact]
        public void AssetProvenanceExplainer_MultiHopGraphRealStreamedResSAndSqlite_ExplainsOriginChainsAndImpact()
        {
            using var temp = new TempDir();

            // A) Synthetic multi-hop graph: GameObject -> MeshRenderer -> Material -> Texture2D
            string scenePath = Path.Combine(temp.Root, "scene.assets");
            File.WriteAllBytes(scenePath, BuildSyntheticSerializedFile(new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeRgba32Texture("Boss_Albedo", 4, 4, FillSolidRgba(4, 4, 255, 128, 64, 255))),
                new SyntheticObj(20, (int)ClassIDType.Material, EncodeMaterial("Boss_Mat", 2000, new[] { ("_MainTex", 0, 10L) }, Array.Empty<(string, float)>(), Array.Empty<(string, Color)>())),
                new SyntheticObj(30, (int)ClassIDType.GameObject, EncodeGameObject("BossRoot", new[] { 31L })),
                new SyntheticObj(31, (int)ClassIDType.MeshRenderer, EncodeMinimalMeshRenderer(30L, new[] { 20L }))
            }));

            using var mgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            mgr.LoadFiles(scenePath);
            var texObj = Assert.IsType<Texture2D>(mgr.assetsFileList[0].Objects.Single(o => o.m_PathID == 10));
            var goObj = Assert.IsType<GameObject>(mgr.assetsFileList[0].Objects.Single(o => o.m_PathID == 30));

            var texProv = AssetProvenanceExplainer.ExplainObject(texObj, baseDirectory: temp.Root);
            Assert.Equal("Boss_Albedo", texProv.Name);
            Assert.Equal(10L, texProv.PathId);
            Assert.Equal("2022.3.20f1", texProv.UnityVersion);
            Assert.False(string.IsNullOrEmpty(texProv.AssetGuid));
            Assert.False(string.IsNullOrEmpty(texProv.ContentSha256));
            Assert.Single(texProv.DirectIncomingReferences);
            Assert.True(texProv.IncomingChains.Count >= 3); // Material, MeshRenderer, GameObject
            Assert.Contains(texProv.IncomingChains, c => c.HopCount == 3 && c.Summary.Contains("BossRoot", StringComparison.Ordinal));
            Assert.Contains("BossRoot", texProv.ExistenceReason, StringComparison.Ordinal);
            Assert.NotNull(texProv.ModifyImpact);
            Assert.Equal(1, texProv.ModifyImpact!.ProvenDirectConsumerCount);
            Assert.Equal(3, texProv.ModifyImpact.ProvenTransitiveConsumerCount);
            Assert.NotNull(texProv.DeleteImpact);
            Assert.True(texProv.DeleteImpact!.WarningCount > 0);

            var goProv = AssetProvenanceExplainer.ExplainObject(goObj, baseDirectory: temp.Root);
            Assert.True(goProv.OutgoingChains.Count >= 3);
            Assert.Contains(goProv.OutgoingChains, c => c.HopCount == 3 && c.Summary.Contains("Boss_Albedo", StringComparison.Ordinal));

            // JSON, Markdown, PlainText exports contain no local absolute paths
            string json = texProv.ToJson();
            string md = texProv.ToMarkdown();
            string txt = texProv.ToPlainText();
            Assert.DoesNotContain(temp.Root, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(temp.Root, md, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(temp.Root, txt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("## Why This Asset Exists", md, StringComparison.Ordinal);
            Assert.Contains("Boss_Albedo", txt, StringComparison.Ordinal);

            // B) Real Unity 6000.5 player-mono streamed Texture2D with external .resS range
            string playerDir = Path.Combine(temp.Root, "player");
            Directory.CreateDirectory(playerDir);
            foreach (var name in new[] { "sharedassets0.assets", "sharedassets0.assets.resS", "sharedassets0.resource" })
            {
                File.Copy(UnityFixtureCorpus.File("6000.5/player-mono/" + name), Path.Combine(playerDir, name));
            }

            using var playerMgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
            playerMgr.LoadFiles(Path.Combine(playerDir, "sharedassets0.assets"));
            var streamedTex = playerMgr.assetsFileList[0].Objects.OfType<Texture2D>()
                .First(t => t.m_StreamData is { size: > 0 } && !string.IsNullOrEmpty(t.m_StreamData.path));
            var streamedProv = AssetProvenanceExplainer.ExplainObject(streamedTex, baseDirectory: playerDir);
            Assert.NotNull(streamedProv.ExternalResourceRange);
            Assert.EndsWith(".resS", streamedProv.ExternalResourceRange!.ResourcePath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(streamedTex.m_StreamData!.offset, streamedProv.ExternalResourceRange.Offset);
            Assert.Equal(streamedTex.m_StreamData.size, streamedProv.ExternalResourceRange.Size);
            Assert.False(string.IsNullOrEmpty(streamedProv.ContentSha256));
            Assert.DoesNotContain(playerDir, streamedProv.ToJson(), StringComparison.OrdinalIgnoreCase);

            // C) SQLite provenance explanation
            string cacheDir = Path.Combine(temp.Root, "sqlite_cache");
            Directory.CreateDirectory(cacheDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var scan = ProjectScanner.ScanFolder(temp.Root);
            string sig = cache.GetFolderSignature(scan);
            string uid10 = "scene.assets#h#10";
            string uid20 = "scene.assets#h#20";
            var handles = new List<AssetHandle>
            {
                AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern("scene.assets", scenePath), uid10, 10, "Boss_Albedo", ClassIDType.Texture2D, "assets/boss.png", 0, 128),
                AssetHandle.CreateWithOrigin(AssetHandleOrigin.Intern("scene.assets", scenePath), uid20, 20, "Boss_Mat", ClassIDType.Material, "assets/boss.mat", 0, 256)
            };
            Assert.True(cache.SaveIndexCache(temp.Root, sig, scan, "2022.3.20f1", handles, markIndexingCompleted: true));
            var rels = new SemanticAssetRelations();
            rels.MaterialTextures.Add(new SemanticMaterialTextureRelation(uid20, uid20, "_MainTex", 0, uid10, 0, 10, true, true));
            using (var session = cache.BeginSemanticStagingSession(temp.Root, sig))
            {
                session.FlushBatch(rels, clearBatch: false);
                Assert.True(session.Commit());
            }

            var sqliteProv = AssetProvenanceExplainer.ExplainFromSqliteCache(cache, temp.Root, sig, uid10);
            Assert.NotNull(sqliteProv);
            Assert.Equal("Boss_Albedo", sqliteProv!.Name);
            Assert.Single(sqliteProv.DirectIncomingReferences);
            Assert.NotNull(sqliteProv.DeleteImpact);
            Assert.True(sqliteProv.DeleteImpact!.WarningCount > 0);
        }

        // =====================================================================
        // 9. Streaming Diff, Duplicate Hashing, and Query Benchmarks
        // =====================================================================

        [Fact]
        public void Benchmarks_StreamingDiffDuplicateAndQueryMetrics()
        {
            using var temp = new TempDir();

            // Benchmark 1: Duplicate hashing (buffered materialization vs streaming pooled SHA-256)
            string dupDir = Path.Combine(temp.Root, "dup_bench");
            Directory.CreateDirectory(dupDir);
            string payloadA = new string('A', 256 * 1024);
            string payloadB = new string('B', 256 * 1024);
            for (int f = 0; f < 8; f++)
            {
                File.WriteAllBytes(
                    Path.Combine(dupDir, $"pack_{f}.assets"),
                    SyntheticSerializedFile.BuildTextAssets(new[]
                    {
                        (1L, "BigA", payloadA),
                        (2L, "BigB", payloadB)
                    }, out _));
            }

            var benchDupBaseline = Measure(() =>
            {
                var groups = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var file in Directory.EnumerateFiles(dupDir, "*.assets"))
                {
                    var allBytes = File.ReadAllBytes(file);
                    using var mgr = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
                    mgr.LoadFiles(file);
                    foreach (var obj in mgr.assetsFileList[0].Objects)
                    {
                        var raw = obj.GetRawData();
                        string h = Convert.ToHexStringLower(SHA256.HashData(raw));
                        groups[h] = groups.TryGetValue(h, out var c) ? c + 1 : 1;
                    }
                    GC.KeepAlive(allBytes);
                }
                return groups.Count;
            });

            var benchDupStreaming = Measure(() =>
            {
                var report = AssetDuplicateDetector.DetectFromDirectory(dupDir);
                return report.ExactDuplicateGroupCount;
            });

            Assert.Equal(2, benchDupStreaming.Result);

            // Benchmark 2: Textual diff (O(N*M) LCS DP matrix on 1,500 lines vs linear-space Myers)
            var linesA = Enumerable.Range(0, 1500).Select(i => $"property_entry_{i:D5} = value_{i}").ToArray();
            var linesB = (string[])linesA.Clone();
            linesB[250] = "property_entry_00250 = CHANGED_A";
            linesB[750] = "property_entry_00750 = CHANGED_B";
            linesB[1250] = "property_entry_01250 = CHANGED_C";
            string textA = string.Join('\n', linesA);
            string textB = string.Join('\n', linesB);

            var benchTextBaseline = Measure(() =>
            {
                int n = linesA.Length;
                int m = linesB.Length;
                var dp = new int[(n + 1) * (m + 1)];
                int stride = m + 1;
                for (int i = n - 1; i >= 0; i--)
                {
                    for (int j = m - 1; j >= 0; j--)
                    {
                        dp[i * stride + j] = string.Equals(linesA[i], linesB[j], StringComparison.Ordinal)
                            ? dp[(i + 1) * stride + (j + 1)] + 1
                            : Math.Max(dp[(i + 1) * stride + j], dp[i * stride + (j + 1)]);
                    }
                }
                return dp[0];
            });

            var benchTextStreaming = Measure(() =>
            {
                var diff = AssetSemanticDiffService.DiffText(textA, textB, "a.json", "b.json");
                return diff.UnchangedLines;
            });

            Assert.Equal(1497, benchTextStreaming.Result);
            Assert.True(benchTextStreaming.AllocatedBytes < benchTextBaseline.AllocatedBytes,
                $"Linear-space Myers ({benchTextStreaming.AllocatedBytes:N0} B) should allocate far less than O(N*M) DP ({benchTextBaseline.AllocatedBytes:N0} B).");

            // Benchmark 3: Real fixture mesh diff (retained decoded buffers vs immediate ReleaseProcessedData)
            bool prevLazy = Mesh.LazyLoadMeshData;
            Mesh.LazyLoadMeshData = true;
            BenchmarkSample benchMeshBaseline;
            BenchmarkSample benchMeshStreaming;
            try
            {
                string realFixture = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
                using var mA = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
                using var mB = new AssetsManager { LazyLoading = false, AutoLoadExternalDependencies = false };
                mA.LoadFiles(realFixture);
                mB.LoadFiles(realFixture);
                var meshA = mA.assetsFileList[0].Objects.OfType<Mesh>().First(m => m.CanReleaseProcessedData);
                var meshB = mB.assetsFileList[0].Objects.OfType<Mesh>().First(m => m.m_PathID == meshA.m_PathID);

                benchMeshBaseline = Measure(() =>
                {
                    var res = AssetSemanticDiffService.DiffMeshes(meshA, meshB, releaseProcessedDataAfterDiff: false);
                    return meshA.IsDataProcessed && meshB.IsDataProcessed ? res.BaselineVertexCount : -1;
                });

                Assert.True(benchMeshBaseline.Result > 0);

                meshA.ReleaseProcessedData();
                meshB.ReleaseProcessedData();

                benchMeshStreaming = Measure(() =>
                {
                    var res = AssetSemanticDiffService.DiffMeshes(meshA, meshB, releaseProcessedDataAfterDiff: true);
                    return (!meshA.IsDataProcessed && !meshB.IsDataProcessed) ? res.BaselineVertexCount : -1;
                });

                Assert.True(benchMeshStreaming.Result > 0);
            }
            finally
            {
                Mesh.LazyLoadMeshData = prevLazy;
            }

            // Benchmark 4: Compound Query across 25,000 indexed assets
            var queryIndex = new ProjectIndex();
            for (int i = 0; i < 25_000; i++)
            {
                var kind = (i % 5) switch
                {
                    0 => ClassIDType.Texture2D,
                    1 => ClassIDType.Material,
                    2 => ClassIDType.Mesh,
                    3 => ClassIDType.TextAsset,
                    _ => ClassIDType.Shader
                };
                queryIndex.AddRecord(
                    $"bundle_{i % 20}.assets",
                    $"bundle_{i % 20}.assets",
                    i + 1,
                    $"Asset_{kind}_{i}",
                    kind,
                    i % 4 == 0 ? "assets/ui/panel" : "assets/world/prop",
                    0,
                    ((i / 5) % 10 + 1) * 1024L);
            }

            var benchQueryLegacy = Measure(() =>
                GlobalProjectQueryService.SearchAssets(
                    new GlobalSearchQuery { QueryText = "type:Texture2D Asset_Texture2D", UnlimitedResults = true },
                    queryIndex).Hits.Count);

            var benchQueryCompound = Measure(() =>
                GlobalProjectQueryService.SearchAssets(
                    new GlobalSearchQuery { QueryText = "type:Texture2D container:assets/ui size:>=4KB size:<=8KB -file:bundle_19", UnlimitedResults = true },
                    queryIndex).Hits.Count);

            Assert.True(benchQueryCompound.Result > 0);

            // Save reproducible benchmark artifact under git-ignored scratch/benchmarks/snapshot-diff/
            string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
            string scratchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "snapshot-diff");
            Directory.CreateDirectory(scratchDir);
            string benchJsonPath = Path.Combine(scratchDir, "benchmarks.json");

            var payload = new
            {
                GeneratedUtc = DateTimeOffset.UtcNow,
                Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                Benchmarks = new object[]
                {
                    new
                    {
                        Name = "DuplicateDetection_8x512KB_StreamingVsBuffered",
                        BaselineElapsedMs = benchDupBaseline.ElapsedMs,
                        StreamingElapsedMs = benchDupStreaming.ElapsedMs,
                        BaselineAllocatedBytes = benchDupBaseline.AllocatedBytes,
                        StreamingAllocatedBytes = benchDupStreaming.AllocatedBytes,
                        BaselineWorkingSetDeltaBytes = benchDupBaseline.WorkingSetDeltaBytes,
                        StreamingWorkingSetDeltaBytes = benchDupStreaming.WorkingSetDeltaBytes
                    },
                    new
                    {
                        Name = "TextualDiff_1500Lines_LinearMyersVsQuadraticDp",
                        BaselineElapsedMs = benchTextBaseline.ElapsedMs,
                        StreamingElapsedMs = benchTextStreaming.ElapsedMs,
                        BaselineAllocatedBytes = benchTextBaseline.AllocatedBytes,
                        StreamingAllocatedBytes = benchTextStreaming.AllocatedBytes,
                        BaselineWorkingSetDeltaBytes = benchTextBaseline.WorkingSetDeltaBytes,
                        StreamingWorkingSetDeltaBytes = benchTextStreaming.WorkingSetDeltaBytes
                    },
                    new
                    {
                        Name = "RealFixtureMeshDiff_LazyReleaseVsRetained",
                        BaselineElapsedMs = benchMeshBaseline.ElapsedMs,
                        StreamingElapsedMs = benchMeshStreaming.ElapsedMs,
                        BaselineAllocatedBytes = benchMeshBaseline.AllocatedBytes,
                        StreamingAllocatedBytes = benchMeshStreaming.AllocatedBytes,
                        BaselineWorkingSetDeltaBytes = benchMeshBaseline.WorkingSetDeltaBytes,
                        StreamingWorkingSetDeltaBytes = benchMeshStreaming.WorkingSetDeltaBytes
                    },
                    new
                    {
                        Name = "GlobalSearch_25kAssets_LegacyVsCompound",
                        BaselineElapsedMs = benchQueryLegacy.ElapsedMs,
                        StreamingElapsedMs = benchQueryCompound.ElapsedMs,
                        BaselineAllocatedBytes = benchQueryLegacy.AllocatedBytes,
                        StreamingAllocatedBytes = benchQueryCompound.AllocatedBytes,
                        BaselineHits = benchQueryLegacy.Result,
                        StreamingHits = benchQueryCompound.Result
                    }
                }
            };

            File.WriteAllText(
                benchJsonPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Assert.True(File.Exists(benchJsonPath));
        }

        // =====================================================================
        // Helpers & Synthetic Unity Format-22 Encoders
        // =====================================================================

        private readonly record struct BenchmarkSample(
            int Result,
            double ElapsedMs,
            long AllocatedBytes,
            long WorkingSetDeltaBytes);

        private static BenchmarkSample Measure(Func<int> action)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long wsBefore = Process.GetCurrentProcess().WorkingSet64;
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            int result = action();
            sw.Stop();
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            long wsAfter = Process.GetCurrentProcess().WorkingSet64;

            return new BenchmarkSample(
                result,
                Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                Math.Max(0L, allocAfter - allocBefore),
                wsAfter - wsBefore);
        }

        private sealed record SyntheticTypeTreeNode(int Level, string Type, string Name, int ByteSize, byte TypeFlags, uint MetaFlag);
        private sealed record SyntheticObj(long PathId, int ClassId, byte[] Data, IReadOnlyList<SyntheticTypeTreeNode>? TypeTree = null);

        private static byte[] BuildSyntheticSerializedFile(
            IReadOnlyList<SyntheticObj> objects,
            IReadOnlyList<string>? externals = null)
        {
            const int headerSize = 48;
            bool hasTypeTrees = objects.Any(static o => o.TypeTree is { Count: > 0 });
            var typeEntries = new List<(int ClassId, IReadOnlyList<SyntheticTypeTreeNode>? Tree)>();
            var objTypeIndices = new int[objects.Count];

            for (int i = 0; i < objects.Count; i++)
            {
                int found = -1;
                for (int t = 0; t < typeEntries.Count; t++)
                {
                    if (typeEntries[t].ClassId == objects[i].ClassId && ReferenceEquals(typeEntries[t].Tree, objects[i].TypeTree))
                    {
                        found = t;
                        break;
                    }
                }
                if (found < 0)
                {
                    found = typeEntries.Count;
                    typeEntries.Add((objects[i].ClassId, objects[i].TypeTree));
                }
                objTypeIndices[i] = found;
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(hasTypeTrees);
            bw.Write(typeEntries.Count);

            for (int t = 0; t < typeEntries.Count; t++)
            {
                var (classId, tree) = typeEntries[t];
                bw.Write(classId);
                bw.Write(false); // stripped
                bw.Write((short)-1); // script type index
                if (classId == (int)ClassIDType.MonoBehaviour)
                {
                    bw.Write(new byte[16]); // script ID
                }
                bw.Write(new byte[16]); // old type hash
                if (hasTypeTrees)
                {
                    WriteTypeTree(bw, tree ?? Array.Empty<SyntheticTypeTreeNode>());
                    bw.Write(0); // type dependencies
                }
            }

            bw.Write(objects.Count);
            long start = 0;
            for (int i = 0; i < objects.Count; i++)
            {
                Align4(bw, ms);
                bw.Write(objects[i].PathId);
                bw.Write(start);
                bw.Write((uint)objects[i].Data.Length);
                bw.Write(objTypeIndices[i]);
                start += (objects[i].Data.Length + 7) & ~7;
            }

            bw.Write(0); // script types
            externals ??= Array.Empty<string>();
            bw.Write(externals.Count);
            for (int i = 0; i < externals.Count; i++)
            {
                bw.Write((byte)0); // tempEmpty
                bw.Write(new byte[16]); // guid
                bw.Write(0); // type
                bw.Write(Encoding.UTF8.GetBytes(externals[i] + "\0"));
            }
            bw.Write(0); // ref types
            bw.Write((byte)0); // user info

            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0) bw.Write((byte)0);
            long dataOffset = ms.Position;

            for (int i = 0; i < objects.Count; i++)
            {
                bw.Write(objects[i].Data);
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

        private static void WriteTypeTree(BinaryWriter bw, IReadOnlyList<SyntheticTypeTreeNode> nodes)
        {
            var strBuf = new MemoryStream();
            var offsets = new Dictionary<string, uint>(StringComparer.Ordinal);
            uint AddString(string s)
            {
                if (offsets.TryGetValue(s, out uint existing)) return existing;
                uint off = (uint)strBuf.Position;
                var raw = Encoding.UTF8.GetBytes(s);
                strBuf.Write(raw, 0, raw.Length);
                strBuf.WriteByte(0);
                offsets[s] = off;
                return off;
            }

            var encoded = new (SyntheticTypeTreeNode Node, uint TypeOff, uint NameOff)[nodes.Count];
            for (int i = 0; i < nodes.Count; i++)
            {
                encoded[i] = (nodes[i], AddString(nodes[i].Type), AddString(nodes[i].Name));
            }

            var strBytes = strBuf.ToArray();
            bw.Write(nodes.Count);
            bw.Write(strBytes.Length);
            for (int i = 0; i < encoded.Length; i++)
            {
                var (node, typeOff, nameOff) = encoded[i];
                bw.Write((ushort)1);
                bw.Write((byte)node.Level);
                bw.Write(node.TypeFlags);
                bw.Write(typeOff);
                bw.Write(nameOff);
                bw.Write(node.ByteSize);
                bw.Write(i);
                bw.Write(node.MetaFlag);
                bw.Write(0UL);
            }
            bw.Write(strBytes);
        }

        private static byte[] FillSolidRgba(int width, int height, byte r, byte g, byte b, byte a)
        {
            var data = new byte[width * height * 4];
            for (int i = 0; i < data.Length; i += 4)
            {
                data[i] = r;
                data[i + 1] = g;
                data[i + 2] = b;
                data[i + 3] = a;
            }
            return data;
        }

        private static byte[] EncodeRgba32Texture(string name, int width, int height, byte[] rgbaPixels)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            WriteAlignedString(bw, ms, name);
            bw.Write(0);
            bw.Write(false);
            bw.Write(false);
            Align4(bw, ms);
            bw.Write(width);
            bw.Write(height);
            bw.Write(rgbaPixels.Length);
            bw.Write(0);
            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1);
            bw.Write(false);
            bw.Write(false);
            bw.Write(false);
            Align4(bw, ms);
            WriteAlignedString(bw, ms, string.Empty);
            bw.Write(false);
            Align4(bw, ms);
            bw.Write(0);
            bw.Write(1);
            bw.Write(2);
            bw.Write(0);
            bw.Write(1);
            bw.Write(0f);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(1);
            bw.Write(0);
            bw.Write(rgbaPixels.Length);
            bw.Write(rgbaPixels);
            bw.Write(0UL);
            bw.Write(0U);
            WriteAlignedString(bw, ms, string.Empty);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeMaterial(
            string name,
            int renderQueue,
            IReadOnlyList<(string Key, int FileId, long PathId)> texEnvs,
            IReadOnlyList<(string Key, float Value)> floats,
            IReadOnlyList<(string Key, Color Value)> colors)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            WriteAlignedString(bw, ms, name);
            WritePPtr(bw, 0, 0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0U);
            bw.Write(false);
            bw.Write(false);
            Align4(bw, ms);
            bw.Write(renderQueue);
            bw.Write(0);
            bw.Write(0);
            bw.Write(texEnvs.Count);
            for (int i = 0; i < texEnvs.Count; i++)
            {
                WriteAlignedString(bw, ms, texEnvs[i].Key);
                WritePPtr(bw, texEnvs[i].FileId, texEnvs[i].PathId);
                bw.Write(1f); bw.Write(1f);
                bw.Write(0f); bw.Write(0f);
            }
            bw.Write(0);
            bw.Write(floats.Count);
            for (int i = 0; i < floats.Count; i++)
            {
                WriteAlignedString(bw, ms, floats[i].Key);
                bw.Write(floats[i].Value);
            }
            bw.Write(colors.Count);
            for (int i = 0; i < colors.Count; i++)
            {
                WriteAlignedString(bw, ms, colors[i].Key);
                bw.Write(colors[i].Value.R);
                bw.Write(colors[i].Value.G);
                bw.Write(colors[i].Value.B);
                bw.Write(colors[i].Value.A);
            }
            bw.Write(0);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeGameObject(string name, IReadOnlyList<long> componentPathIds)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(componentPathIds.Count);
            for (int i = 0; i < componentPathIds.Count; i++) WritePPtr(bw, 0, componentPathIds[i]);
            bw.Write(0);
            WriteAlignedString(bw, ms, name);
            bw.Write((ushort)0);
            bw.Write(true);
            Align4(bw, ms);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeMinimalMeshRenderer(long gameObjectPathId, IReadOnlyList<long> materialPathIds)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            WritePPtr(bw, 0, gameObjectPathId);
            bw.Write(true);
            bw.Write((byte)1); bw.Write((byte)1); bw.Write((byte)1); bw.Write((byte)0);
            bw.Write((byte)1); bw.Write((byte)1); bw.Write((byte)1); bw.Write((byte)0); bw.Write((byte)0);
            Align4(bw, ms);
            bw.Write(1U);
            bw.Write(0);
            bw.Write((ushort)0xFFFF); bw.Write((ushort)0xFFFF);
            bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(materialPathIds.Count);
            for (int i = 0; i < materialPathIds.Count; i++) WritePPtr(bw, 0, materialPathIds[i]);
            bw.Write((ushort)0); bw.Write((ushort)0);
            WritePPtr(bw, 0, 0); WritePPtr(bw, 0, 0); WritePPtr(bw, 0, 0);
            bw.Write(0U); bw.Write((short)0); bw.Write((short)0);
            WritePPtr(bw, 0, 0); WritePPtr(bw, 0, 0);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] EncodeMonoBehaviourFields(string name, long targetPathId, int health, float speed)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            WritePPtr(bw, 0, 0);
            bw.Write((byte)1);
            Align4(bw, ms);
            WritePPtr(bw, 0, 0);
            WriteAlignedString(bw, ms, name);
            WritePPtr(bw, 0, targetPathId);
            bw.Write(health);
            bw.Write(speed);
            bw.Flush();
            return ms.ToArray();
        }

        private static IReadOnlyList<SyntheticTypeTreeNode> BuildMonoBehaviourTypeTree()
        {
            return new[]
            {
                new SyntheticTypeTreeNode(0, "MonoBehaviour", "Base", -1, 0, 0),
                new SyntheticTypeTreeNode(1, "PPtr<GameObject>", "m_GameObject", 12, 0, 0),
                new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
                new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
                new SyntheticTypeTreeNode(1, "UInt8", "m_Enabled", 1, 0, 0x4000),
                new SyntheticTypeTreeNode(1, "PPtr<MonoScript>", "m_Script", 12, 0, 0),
                new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
                new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
                new SyntheticTypeTreeNode(1, "string", "m_Name", -1, 0, 0x4000),
                new SyntheticTypeTreeNode(2, "Array", "Array", -1, 1, 0x4000),
                new SyntheticTypeTreeNode(3, "int", "size", 4, 0, 0),
                new SyntheticTypeTreeNode(3, "char", "data", 1, 0, 0),
                new SyntheticTypeTreeNode(1, "PPtr<Texture2D>", "m_Icon", 12, 0, 0),
                new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
                new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
                new SyntheticTypeTreeNode(1, "int", "m_Health", 4, 0, 0),
                new SyntheticTypeTreeNode(1, "float", "m_Speed", 4, 0, 0)
            };
        }

        private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
        {
            bw.Write(fileId);
            bw.Write(pathId);
        }

        private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
        {
            var raw = Encoding.UTF8.GetBytes(value);
            bw.Write(raw.Length);
            bw.Write(raw);
            Align4(bw, ms);
        }

        private static void Align4(BinaryWriter bw, MemoryStream ms)
        {
            while (ms.Position % 4 != 0) bw.Write((byte)0);
        }

        private static bool HasUtf8Bom(byte[] bytes) =>
            bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

        private sealed class TempDir : IDisposable
        {
            public string Root { get; }

            public TempDir()
            {
                Root = Path.Combine(Path.GetTempPath(), "AssetStudio_P8Tests_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Root);
            }

            public void Dispose()
            {
                try
                {
                    SqliteConnection.ClearAllPools();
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
    }
}
