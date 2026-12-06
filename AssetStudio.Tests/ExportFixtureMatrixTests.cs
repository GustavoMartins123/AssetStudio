#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio;
using AssetStudio.BatchExport;
using AssetStudio.Interchange;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExportFixtureMatrixTests
    {
        private static readonly string[] ExpectedUnityVersions =
        {
            "5.6",
            "2017.4",
            "2018.4",
            "2019.4",
            "2020.3",
            "2021.3",
            "2022.3",
            "6000.0",
            "6000.3",
            "6000.5",
            "7000.0.0a22"
        };

        public static IEnumerable<object[]> UnityFixtureVersions()
        {
            foreach (string version in ExpectedUnityVersions)
            {
                yield return new object[] { version };
            }
        }

        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(
                Path.GetTempPath(),
                "AssetStudio_FixtureMatrix_" + prefix + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDir(string dir)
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

        private static string GetPrimaryFixturePath(string unityVersion)
        {
            return UnityFixtureCorpus.File($"{unityVersion}/fixture/StandaloneWindows64/lz4/fixture");
        }

        private static List<string> GetVersionBundlePaths(string unityVersion)
        {
            var paths = new List<string> { GetPrimaryFixturePath(unityVersion) };
            string versionRoot = Path.Combine(UnityFixtureCorpus.Root, unityVersion);

            string spritesPath = Path.Combine(versionRoot, "StandaloneWindows64", "sprites");
            if (File.Exists(spritesPath))
            {
                paths.Add(spritesPath);
            }

            string hdrTerrainPath = Path.Combine(versionRoot, "StandaloneWindows64", "hdr-terrain");
            if (File.Exists(hdrTerrainPath))
            {
                paths.Add(hdrTerrainPath);
            }

            return paths;
        }

        private static AssetsManager LoadFixtures(params string[] paths)
        {
            var manager = new AssetsManager
            {
                LazyLoading = false,
                ReportInputFailures = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false
            };
            manager.LoadFiles(paths);
            return manager;
        }

        [Fact]
        public void FixtureMatrix_EnumeratesAllElevenUnityVersions()
        {
            Assert.Equal(11, ExpectedUnityVersions.Length);
            Assert.True(Directory.Exists(UnityFixtureCorpus.Root), $"Missing fixture root: {UnityFixtureCorpus.Root}");

            foreach (string version in ExpectedUnityVersions)
            {
                string versionDir = Path.Combine(UnityFixtureCorpus.Root, version);
                Assert.True(Directory.Exists(versionDir), $"Missing Unity fixture directory: {version}");
                string primaryPath = GetPrimaryFixturePath(version);
                Assert.True(File.Exists(primaryPath), $"Missing primary fixture for Unity {version}: {primaryPath}");
            }
        }

        [Theory]
        [MemberData(nameof(UnityFixtureVersions))]
        public void BatchExportEngine_AllUnityVersions_DeterministicSha256AndResume(string unityVersion)
        {
            string fixturePath = GetPrimaryFixturePath(unityVersion);
            string run1Dir = CreateTempDir($"batch_{unityVersion}_r1");
            string run2Dir = CreateTempDir($"batch_{unityVersion}_r2");
            try
            {
                var preset = ExportPreset.CreateDefault();
                preset.PathLayout.Layout = ExportDirectoryLayout.ByType;
                preset.PathLayout.CollisionPolicy = ExportCollisionPolicy.Suffix;
                preset.Execution.ResumeEnabled = true;
                preset.Execution.VerifyChecksumsOnResume = true;
                preset.Filter.IncludeTypes.AddRange(new[]
                {
                    ClassIDType.Texture2D,
                    ClassIDType.TextAsset,
                    ClassIDType.Mesh,
                    ClassIDType.AudioClip,
                    ClassIDType.Sprite
                });

                BatchExportResult run1;
                using (var mgr1 = LoadFixtures(fixturePath))
                {
                    run1 = new BatchExportEngine(mgr1, preset).Execute(new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = run1Dir
                    });
                }

                BatchExportResult run2;
                using (var mgr2 = LoadFixtures(fixturePath))
                {
                    run2 = new BatchExportEngine(mgr2, preset).Execute(new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = run2Dir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, run1.OutcomeStatus);
                Assert.Equal(ExportOutcomeStatus.Completed, run2.OutcomeStatus);
                Assert.True(
                    run1.Manifest.Summary.ExportedCount > 0,
                    $"Unity {unityVersion}: expected at least 1 exported asset.");
                Assert.Equal(run1.Manifest.Summary.ExportedCount, run2.Manifest.Summary.ExportedCount);
                Assert.Equal(run1.Manifest.Entries.Count, run2.Manifest.Entries.Count);

                for (int i = 0; i < run1.Manifest.Entries.Count; i++)
                {
                    var e1 = run1.Manifest.Entries[i];
                    var e2 = run2.Manifest.Entries[i];
                    Assert.Equal(e1.SourceKey, e2.SourceKey);
                    Assert.Equal(e1.OutputRelativePath, e2.OutputRelativePath);
                    Assert.Equal(e1.Status, e2.Status);
                    Assert.Equal(e1.Sha256, e2.Sha256);
                    Assert.Equal(e1.OutputByteSize, e2.OutputByteSize);

                    if (e1.Status == BatchEntryStatus.Exported)
                    {
                        string outPath1 = Path.Combine(
                            run1Dir,
                            e1.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                        Assert.True(File.Exists(outPath1), $"Unity {unityVersion}: missing output file {outPath1}");
                        Assert.Equal(e1.Sha256, BatchExportManifest.ComputeFileSha256(outPath1));
                    }
                }

                var firstExported = run1.Manifest.Entries.First(e => e.Status == BatchEntryStatus.Exported);
                string firstExportedPath = Path.Combine(
                    run1Dir,
                    firstExported.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                var sentinelTimestamp = new DateTime(2021, 6, 15, 12, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(firstExportedPath, sentinelTimestamp);

                BatchExportResult resumeRun;
                using (var mgrResume = LoadFixtures(fixturePath))
                {
                    resumeRun = new BatchExportEngine(mgrResume, preset).Execute(new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = run1Dir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, resumeRun.OutcomeStatus);
                Assert.Equal(0, resumeRun.Manifest.Summary.ExportedCount);
                Assert.Equal(run1.Manifest.Summary.ExportedCount, resumeRun.Manifest.Summary.ResumedSkippedCount);
                Assert.Equal(sentinelTimestamp, File.GetLastWriteTimeUtc(firstExportedPath));
            }
            finally
            {
                TryDeleteDir(run1Dir);
                TryDeleteDir(run2Dir);
            }
        }

        [Theory]
        [MemberData(nameof(UnityFixtureVersions))]
        public void SpecializedExport_AllUnityVersions_TexturesSpritesAudioAnimationAndSerializedRoundTrip(string unityVersion)
        {
            var bundlePaths = GetVersionBundlePaths(unityVersion);
            string tempDir = CreateTempDir($"spec_{unityVersion}");
            try
            {
                using var manager = LoadFixtures(bundlePaths.ToArray());
                var allObjects = manager.assetsFileList.SelectMany(f => f.Objects).ToList();
                Assert.NotEmpty(allObjects);

                // 1. Textures: decoded export + RawPayload deterministic export
                var textures = allObjects
                    .OfType<Texture2D>()
                    .Where(t => t.m_Width > 0 && t.m_Height > 0 && t.image_data != null && t.image_data.Size > 0)
                    .ToList();
                Assert.NotEmpty(textures);

                var sampleTextures = new List<Texture2D>();
                var hdrTex = textures.FirstOrDefault(t => HdrTextureExporter.IsHdrFormat(t.m_TextureFormat));
                if (hdrTex != null)
                {
                    sampleTextures.Add(hdrTex);
                }

                foreach (var tex in textures)
                {
                    if (sampleTextures.Count >= 3)
                    {
                        break;
                    }

                    if (!sampleTextures.Contains(tex))
                    {
                        sampleTextures.Add(tex);
                    }
                }

                int texIdx = 0;
                foreach (var tex in sampleTextures)
                {
                    texIdx++;
                    string decodedDir = Path.Combine(tempDir, $"tex_dec_{texIdx}");
                    var decoded = AdvancedTextureExporter.Export(tex, decodedDir, $"tex_{texIdx}");
                    Assert.True(
                        decoded.Success,
                        $"Unity {unityVersion} Texture2D '{tex.m_Name}' ({tex.m_TextureFormat}) decoded export failed: {decoded.ErrorMessage}");
                    Assert.True(File.Exists(decoded.PrimaryOutputPath));
                    Assert.NotNull(decoded.MetadataPath);
                    Assert.True(File.Exists(decoded.MetadataPath!));
                    Assert.Equal(tex.m_Width, decoded.Metadata.Width);
                    Assert.Equal(tex.m_Height, decoded.Metadata.Height);

                    var rawOpts = new TextureExportOptions { Mode = TextureExportMode.RawPayload };
                    var raw1 = AdvancedTextureExporter.Export(tex, Path.Combine(tempDir, $"tex_raw1_{texIdx}"), $"tex_{texIdx}", rawOpts);
                    var raw2 = AdvancedTextureExporter.Export(tex, Path.Combine(tempDir, $"tex_raw2_{texIdx}"), $"tex_{texIdx}", rawOpts);
                    Assert.True(raw1.Success, $"Unity {unityVersion} RawPayload export failed: {raw1.ErrorMessage}");
                    Assert.True(raw2.Success, $"Unity {unityVersion} RawPayload export 2 failed: {raw2.ErrorMessage}");
                    Assert.Empty(raw1.LossEntries);
                    Assert.Equal(tex.image_data.GetData(), File.ReadAllBytes(raw1.PrimaryOutputPath));
                    Assert.False(string.IsNullOrWhiteSpace(raw1.Metadata.RawPayloadSha256));
                    Assert.Equal(File.ReadAllText(raw1.MetadataPath!), File.ReadAllText(raw2.MetadataPath!));
                }

                // 2. Sprites and SpriteAtlases (where present)
                var atlases = allObjects.OfType<SpriteAtlas>().ToList();
                foreach (var atlas in atlases.Take(2))
                {
                    var doc1 = SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
                    var doc2 = SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
                    string json1 = SpriteAtlasStructuredExporter.SerializeToJson(doc1);
                    string json2 = SpriteAtlasStructuredExporter.SerializeToJson(doc2);
                    Assert.Equal(json1, json2);
                    using var parsed = JsonDocument.Parse(json1);
                    Assert.Equal(1, parsed.RootElement.GetProperty("schemaVersion").GetInt32());
                }

                var sprites = allObjects.OfType<Sprite>().ToList();
                foreach (var sprite in sprites.Take(3))
                {
                    var sp1 = SpriteAtlasStructuredExporter.ExtractSprite(sprite);
                    var sp2 = SpriteAtlasStructuredExporter.ExtractSprite(sprite);
                    Assert.Equal(
                        SpriteAtlasStructuredExporter.SerializeToJson(sp1),
                        SpriteAtlasStructuredExporter.SerializeToJson(sp2));
                    Assert.True(sp1.Rect.Width >= 0f && sp1.Rect.Height >= 0f);
                }

                // 3. AudioClips (where present)
                var audioClips = allObjects.OfType<AudioClip>().ToList();
                int audioIdx = 0;
                foreach (var clip in audioClips.Take(2))
                {
                    audioIdx++;
                    var res1 = AudioMetadataExporter.Export(clip, Path.Combine(tempDir, $"audio1_{audioIdx}"), $"clip_{audioIdx}");
                    var res2 = AudioMetadataExporter.Export(clip, Path.Combine(tempDir, $"audio2_{audioIdx}"), $"clip_{audioIdx}");
                    Assert.True(
                        res1.Success,
                        $"Unity {unityVersion} AudioClip '{clip.m_Name}' export failed: {res1.ErrorMessage}");
                    Assert.True(res2.Success, res2.ErrorMessage);
                    Assert.True(File.Exists(res1.PrimaryOutputPath));
                    Assert.NotNull(res1.MetadataPath);
                    Assert.True(File.Exists(res1.MetadataPath!));
                    Assert.True(res1.Metadata.Channels > 0);
                    Assert.True(res1.Metadata.SampleRate > 0);
                    Assert.True(res1.Metadata.DurationSeconds > 0d);
                    Assert.Equal(File.ReadAllBytes(res1.PrimaryOutputPath), File.ReadAllBytes(res2.PrimaryOutputPath));
                    Assert.Equal(File.ReadAllText(res1.MetadataPath!), File.ReadAllText(res2.MetadataPath!));

                    if (res1.PrimaryOutputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] wavBytes = File.ReadAllBytes(res1.PrimaryOutputPath);
                        Assert.True(AudioMetadataExporter.TryInspectWav(wavBytes, out var wavInfo));
                        Assert.True(wavInfo.Channels > 0);
                        Assert.True(wavInfo.SampleRate > 0);
                    }
                }

                // 4. 2D Animations (where present)
                var animClips = allObjects.OfType<AnimationClip>().ToList();
                foreach (var animClip in animClips.Take(2))
                {
                    var doc1 = Animation2DExporter.ExtractClip(animClip);
                    var doc2 = Animation2DExporter.ExtractClip(animClip);
                    Assert.Equal(
                        Animation2DExporter.SerializeToJson(doc1),
                        Animation2DExporter.SerializeToJson(doc2));
                }

                // 5. Serialized Asset Data: JSON + ASBD v1 binary round-trip
                var typeTreeObjects = allObjects
                    .Where(o => o.serializedType?.m_Type?.m_Nodes != null && o.serializedType.m_Type.m_Nodes.Count > 0)
                    .GroupBy(o => o.type)
                    .Select(g => g.First())
                    .Take(3)
                    .ToList();
                Assert.NotEmpty(typeTreeObjects);

                foreach (var obj in typeTreeObjects)
                {
                    var doc = SerializedAssetDataExporter.Extract(obj);
                    Assert.True(doc.HasTypeTree, $"Unity {unityVersion} object {obj.type} missing TypeTree.");
                    Assert.NotEmpty(doc.TypeTreeSchema);

                    string json1 = SerializedAssetDataExporter.SerializeToJson(doc);
                    string json2 = SerializedAssetDataExporter.SerializeToJson(doc);
                    Assert.Equal(json1, json2);

                    byte[] bin1 = SerializedAssetDataExporter.SerializeToBinary(doc);
                    byte[] bin2 = SerializedAssetDataExporter.SerializeToBinary(doc);
                    Assert.Equal(bin1, bin2);
                    Assert.True(bin1.Length >= 8);
                    Assert.Equal((byte)'A', bin1[0]);
                    Assert.Equal((byte)'S', bin1[1]);
                    Assert.Equal((byte)'B', bin1[2]);
                    Assert.Equal((byte)'D', bin1[3]);

                    Assert.True(
                        SerializedAssetDataExporter.VerifyRoundTrip(doc, bin1, out string? mismatch),
                        $"Unity {unityVersion} ASBD round-trip mismatch for {obj.type}: {mismatch}");
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Theory]
        [MemberData(nameof(UnityFixtureVersions))]
        public void ModelInterchangeExporter_AllUnityVersions_GltfGlbFbxValidatedWithLossReportAndDeterminism(string unityVersion)
        {
            string fixturePath = GetPrimaryFixturePath(unityVersion);
            string tempDir = CreateTempDir($"interchange_{unityVersion}");
            try
            {
                using var manager = LoadFixtures(fixturePath);
                var gameObjects = manager.assetsFileList
                    .SelectMany(f => f.Objects)
                    .OfType<GameObject>()
                    .Where(go => go.m_MeshRenderer != null || go.m_SkinnedMeshRenderer != null || go.m_Transform != null)
                    .ToList();

                Assert.NotEmpty(gameObjects);

                var clips = manager.assetsFileList
                    .SelectMany(f => f.Objects)
                    .OfType<AnimationClip>()
                    .ToArray();

                var roots = gameObjects
                    .Where(go => go.m_Transform == null || !go.m_Transform.m_Father.TryGet(out _))
                    .ToList();
                if (roots.Count == 0)
                {
                    roots = new List<GameObject> { gameObjects[0] };
                }

                var converter = new ModelConverter("FixtureScene", roots, ImageFormat.Png, clips.Length > 0 ? clips : null);

                // 1. GLB export + validation + determinism
                string glbA = Path.Combine(tempDir, "scene_a.glb");
                string glbB = Path.Combine(tempDir, "scene_b.glb");
                var glbRepA = ModelInterchangeExporter.Export(converter, glbA, ModelExportProfile.VisualizationWebGlb);
                var glbRepB = ModelInterchangeExporter.Export(converter, glbB, ModelExportProfile.VisualizationWebGlb);

                Assert.True(
                    glbRepA.IsValid,
                    $"Unity {unityVersion} GLB invalid: {string.Join("; ", glbRepA.GltfValidation?.Errors ?? new List<string>())}");
                Assert.NotNull(glbRepA.GltfValidation);
                Assert.NotNull(glbRepA.Losses);
                var glbDirectValidation = Gltf2StructuralValidator.ValidateGlbFile(glbA);
                Assert.True(
                    glbDirectValidation.IsValid,
                    $"Unity {unityVersion} direct GLB validation failed: {string.Join("; ", glbDirectValidation.Errors)}");
                Assert.Equal(glbRepA.Sha256Hex, glbRepB.Sha256Hex);
                Assert.Equal(File.ReadAllBytes(glbA), File.ReadAllBytes(glbB));

                // 2. Split glTF (.gltf + .bin) export + validation + determinism
                string gltfDirA = Path.Combine(tempDir, "gltf_a");
                string gltfDirB = Path.Combine(tempDir, "gltf_b");
                string gltfA = Path.Combine(gltfDirA, "scene.gltf");
                string gltfB = Path.Combine(gltfDirB, "scene.gltf");
                var gltfRepA = ModelInterchangeExporter.Export(converter, gltfA, ModelExportProfile.VisualizationWebGltf);
                var gltfRepB = ModelInterchangeExporter.Export(converter, gltfB, ModelExportProfile.VisualizationWebGltf);

                Assert.True(
                    gltfRepA.IsValid,
                    $"Unity {unityVersion} glTF invalid: {string.Join("; ", gltfRepA.GltfValidation?.Errors ?? new List<string>())}");
                Assert.NotNull(gltfRepA.GltfValidation);
                Assert.NotNull(gltfRepA.Losses);
                Assert.Equal(gltfRepA.Sha256Hex, gltfRepB.Sha256Hex);
                Assert.Equal(File.ReadAllBytes(gltfA), File.ReadAllBytes(gltfB));

                string binA = Path.Combine(gltfDirA, "scene.bin");
                string binB = Path.Combine(gltfDirB, "scene.bin");
                if (File.Exists(binA))
                {
                    Assert.True(File.Exists(binB));
                    Assert.Equal(File.ReadAllBytes(binA), File.ReadAllBytes(binB));
                }

                // 3. Binary FBX 7400 export + FbxFormatValidator + explicit loss report + determinism
                string fbxA = Path.Combine(tempDir, "scene_a.fbx");
                string fbxB = Path.Combine(tempDir, "scene_b.fbx");
                var fbxRepA = ModelInterchangeExporter.Export(converter, fbxA, ModelExportProfile.ModelingMaya);
                var fbxRepB = ModelInterchangeExporter.Export(converter, fbxB, ModelExportProfile.ModelingMaya);

                Assert.True(
                    fbxRepA.IsValid,
                    $"Unity {unityVersion} FBX invalid: {string.Join("; ", fbxRepA.FbxValidation?.Errors ?? new List<string>())}");
                Assert.NotNull(fbxRepA.FbxValidation);
                Assert.NotNull(fbxRepA.Losses);
                var fbxDirectValidation = FbxFormatValidator.ValidateFile(fbxA);
                Assert.True(
                    fbxDirectValidation.IsValid,
                    $"Unity {unityVersion} direct FBX validation failed: {string.Join("; ", fbxDirectValidation.Errors)}");
                Assert.Equal(fbxRepA.Sha256Hex, fbxRepB.Sha256Hex);
                Assert.Equal(File.ReadAllBytes(fbxA), File.ReadAllBytes(fbxB));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }
    }
}
