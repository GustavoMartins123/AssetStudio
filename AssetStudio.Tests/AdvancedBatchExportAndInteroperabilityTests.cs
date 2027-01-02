#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.BatchExport;
using AssetStudio.CLI;
using AssetStudio.Interchange;
using AssetStudio.SpecializedExport;
using AssetStudio.UseCases;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class AdvancedBatchExportAndInteroperabilityTests
    {
        private sealed class SyntheticImported : IImported
        {
            public ImportedFrame RootFrame { get; set; } = new();
            public List<ImportedMesh> MeshList { get; set; } = new();
            public List<ImportedMaterial> MaterialList { get; set; } = new();
            public List<ImportedTexture> TextureList { get; set; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
            public List<ImportedMorph> MorphList { get; set; } = new();
            public List<ImportedCamera> CameraList { get; set; } = new();
            public List<ImportedLight> LightList { get; set; } = new();
        }

        // ------------------------------------------------------------------
        // 1. Versioned Preset Migration (v1 -> v2) & Shared GUI/CLI Library Parity
        // ------------------------------------------------------------------

        [Fact]
        public void ExportPreset_V1Migration_AndSharedGuiCliLibraryParity()
        {
            string tempDir = CreateTempDir("preset_lib_parity");
            try
            {
                string libraryDir = Path.Combine(tempDir, "shared-presets");
                string v1File = Path.Combine(tempDir, "legacy-v1-preset.json");

                // Genuine schemaVersion: 1 JSON preset (no v2 fields).
                const string v1Json = """
                {
                  "schemaVersion": 1,
                  "name": "legacy-textures",
                  "description": "Legacy v1 preset",
                  "format": {
                    "imageFormat": "Png",
                    "webpQuality": 90,
                    "webpLossless": false,
                    "modelFormat": "Glb",
                    "audioExportMode": "Decode",
                    "restoreTextAssetExtension": true,
                    "unpackNormalMaps": true
                  },
                  "pathLayout": {
                    "layout": "ByType",
                    "includePathIdInName": false,
                    "collisionPolicy": "Suffix",
                    "maxSegmentLength": 120
                  },
                  "filter": {
                    "includeTypes": ["Texture2D", "TextAsset"]
                  },
                  "execution": {
                    "overwritePolicy": "SkipValidResume",
                    "resumeEnabled": true,
                    "verifyChecksumsOnResume": true,
                    "manifestFileName": "batch-export-manifest.json",
                    "dryRun": false,
                    "continueOnError": true
                  }
                }
                """;
                File.WriteAllText(v1File, v1Json, Encoding.UTF8);

                var migrated = ExportPreset.LoadFromFile(v1File);
                Assert.Equal(ExportPreset.CurrentSchemaVersion, migrated.SchemaVersion);
                Assert.Equal(1, migrated.MigratedFromSchemaVersion);
                Assert.Equal("legacy-textures", migrated.Name);
                Assert.True(migrated.Format.ValidateModels);
                Assert.Equal(64, migrated.Execution.ManifestCheckpointInterval);
                Assert.True(migrated.Execution.ComputeSourceChecksums);

                // Equivalent v2 preset must compute the exact same OptionsFingerprint as the migrated v1 preset.
                var equivalentV2 = ExportPreset.CreateDefault();
                equivalentV2.Name = "legacy-textures";
                equivalentV2.Filter.IncludeTypes.AddRange(new[] { ClassIDType.Texture2D, ClassIDType.TextAsset });
                Assert.Equal(equivalentV2.ComputeOptionsFingerprint(), migrated.ComputeOptionsFingerprint());

                // Verify all 7 built-in read-only templates exist and cannot be overwritten or deleted.
                var library = BatchExportUseCases.CreatePresetLibrary(libraryDir);
                var builtIns = library.ListPresets();
                string[] expectedTemplates =
                {
                    "default",
                    "by-container",
                    "flat",
                    "interchange-glb-validated",
                    "interchange-fbx-validated",
                    "sprite-atlas-structured",
                    "interchange-usdz-evaluation"
                };
                foreach (var tpl in expectedTemplates)
                {
                    Assert.Contains(builtIns, e => e.IsBuiltIn && e.Name == tpl);
                }

                Assert.Throws<InvalidOperationException>(() => library.SaveUserPreset(ExportPreset.CreateDefault()));
                Assert.Throws<InvalidOperationException>(() => library.DeleteUserPreset("default"));

                // Create & save custom preset via GUI ViewModel -> run identically in CLI via --preset <name> --preset-dir.
                using var guiVm = new BatchExportPresetViewModel(presetDirectory: libraryDir);
                guiVm.CreateNewPreset("studio-shared-custom");
                guiVm.ImageFormat = ImageFormat.Png;
                guiVm.DirectoryLayout = ExportDirectoryLayout.ByContainer;
                guiVm.CollisionPolicy = ExportCollisionPolicy.PathIdSuffix;
                guiVm.ValidateModels = true;
                guiVm.SetIncludeTypes(new[] { ClassIDType.Texture2D, ClassIDType.TextAsset });
                Assert.True(guiVm.CanSaveCurrentPreset);
                guiVm.SavePresetCommand.Execute();

                string guiFingerprint = guiVm.OptionsFingerprint;
                Assert.Equal(64, guiFingerprint.Length);

                // CLI --list-presets sees the GUI-created preset with identical fingerprint.
                using (var listOut = new StringWriter())
                using (var listErr = new StringWriter())
                {
                    int listCode = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--list-presets",
                        "--preset-dir", libraryDir,
                        "--json"
                    }, listOut, listErr);

                    Assert.Equal(CliRunner.ExitSuccess, listCode);
                    using var doc = JsonDocument.Parse(listOut.ToString());
                    var presetsArr = doc.RootElement.GetProperty("presets").EnumerateArray().ToList();
                    var found = presetsArr.Single(p => p.GetProperty("name").GetString() == "studio-shared-custom");
                    Assert.False(found.GetProperty("isBuiltIn").GetBoolean());
                    Assert.Equal(guiFingerprint, found.GetProperty("optionsFingerprint").GetString());
                }

                // Execute identical batch export from GUI preset snapshot AND from CLI referencing the shared library name.
                string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                string cliOutDir = Path.Combine(tempDir, "cli-out");
                string guiOutDir = Path.Combine(tempDir, "gui-out");

                using (var cliOut = new StringWriter())
                using (var cliErr = new StringWriter())
                {
                    int code = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--output", cliOutDir,
                        "--preset-dir", libraryDir,
                        "--preset", "studio-shared-custom",
                        "--json"
                    }, cliOut, cliErr);

                    Assert.Equal(CliRunner.ExitSuccess, code);
                    using var doc = JsonDocument.Parse(cliOut.ToString());
                    Assert.Equal(guiFingerprint, doc.RootElement.GetProperty("optionsFingerprint").GetString());
                }

                using (var mgr = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture"))
                {
                    var guiResult = BatchExportUseCases.ExecuteBatchExport(
                        mgr,
                        guiVm.BuildCurrentPresetSnapshot(),
                        new BatchExportRequest { InputPath = fixturePath, OutputDirectory = guiOutDir });

                    var cliManifest = BatchExportManifest.TryLoadFromFile(Path.Combine(cliOutDir, "batch-export-manifest.json"));
                    Assert.NotNull(cliManifest);
                    Assert.Equal(guiResult.Manifest.OptionsFingerprint, cliManifest!.OptionsFingerprint);
                    Assert.Equal(guiResult.Manifest.Entries.Count, cliManifest.Entries.Count);

                    for (int i = 0; i < guiResult.Manifest.Entries.Count; i++)
                    {
                        Assert.Equal(guiResult.Manifest.Entries[i].OutputRelativePath, cliManifest.Entries[i].OutputRelativePath);
                        Assert.Equal(guiResult.Manifest.Entries[i].Sha256, cliManifest.Entries[i].Sha256);
                        Assert.Equal(guiResult.Manifest.Entries[i].SourceSha256, cliManifest.Entries[i].SourceSha256);
                    }
                }

                // CLI saves a named preset to the library -> GUI RefreshPresets sees it cleanly.
                using (var saveOut = new StringWriter())
                using (var saveErr = new StringWriter())
                {
                    int saveCode = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--output", Path.Combine(tempDir, "dry"),
                        "--preset-dir", libraryDir,
                        "--save-preset", "cli-created-preset",
                        "--type", "TextAsset",
                        "--dry-run",
                        "--json"
                    }, saveOut, saveErr);
                    Assert.Equal(CliRunner.ExitSuccess, saveCode);
                }

                guiVm.RefreshPresetsCommand.Execute();
                Assert.Contains(guiVm.Presets, p => p.Name == "cli-created-preset" && !p.IsBuiltIn);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 2. Resumable Batch Export Without Duplication, Mid-Run Cancellation,
        //    Incremental Checkpoints, Corrupted Output & Source-Change Detection
        // ------------------------------------------------------------------

        [Fact]
        public void BatchExport_MidRunCancellation_Checkpointing_ResumeWithoutDuplication_AndSourceSha256Change()
        {
            string tempDir = CreateTempDir("resume_cancel");
            try
            {
                string outDir = Path.Combine(tempDir, "out");
                const int totalAssets = 80;
                const int cancelAfter = 35;

                using var manager = CreateSyntheticTextAssetManager(totalAssets, payloadSalt: "v1");
                var preset = ExportPreset.CreateDefault();
                preset.Filter.IncludeTypes.Add(ClassIDType.TextAsset);
                preset.Execution.ResumeEnabled = true;
                preset.Execution.VerifyChecksumsOnResume = true;
                preset.Execution.ComputeSourceChecksums = true;
                preset.Execution.ManifestCheckpointInterval = 10;

                // Run 1: Cancel cleanly halfway through (after 35 assets).
                using var cts = new CancellationTokenSource();
                var engine1 = new BatchExportEngine(manager, preset);
                var run1 = engine1.Execute(new BatchExportRequest
                {
                    InputPath = tempDir,
                    OutputDirectory = outDir,
                    CancellationToken = cts.Token,
                    ProgressCallback = p =>
                    {
                        if (p.ProcessedCount >= cancelAfter)
                        {
                            cts.Cancel();
                        }
                    }
                });

                Assert.True(run1.WasCancelled);
                Assert.Equal(ExportOutcomeStatus.Cancelled, run1.OutcomeStatus);
                Assert.Equal(cancelAfter, run1.Manifest.Summary.ExportedCount);
                Assert.True(run1.Manifest.Summary.CheckpointCount >= 3, $"Expected >= 3 checkpoints, got {run1.Manifest.Summary.CheckpointCount}.");
                Assert.All(run1.Manifest.Entries, e =>
                {
                    Assert.Equal(64, e.SourceSha256.Length);
                    Assert.Equal(64, e.Sha256.Length);
                    Assert.Equal(e.Sha256, e.OutputSha256);
                });

                // Record timestamp on first file to prove resume does NOT touch valid outputs.
                var firstEntry = run1.Manifest.Entries[0];
                string firstFile = Path.Combine(outDir, firstEntry.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                var sentinelTime = new DateTime(2021, 6, 15, 12, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(firstFile, sentinelTime);

                // Run 2: Resume after cancellation -> 35 skipped, 45 newly exported, ZERO duplicates.
                var run2 = new BatchExportEngine(manager, preset).Execute(new BatchExportRequest
                {
                    InputPath = tempDir,
                    OutputDirectory = outDir
                });

                Assert.False(run2.WasCancelled);
                Assert.Equal(ExportOutcomeStatus.Completed, run2.OutcomeStatus);
                Assert.Equal(cancelAfter, run2.Manifest.Summary.ResumedSkippedCount);
                Assert.Equal(totalAssets - cancelAfter, run2.Manifest.Summary.ExportedCount);
                Assert.Equal(sentinelTime, File.GetLastWriteTimeUtc(firstFile));

                string[] filesAfterRun2 = Directory.GetFiles(Path.Combine(outDir, "TextAsset"));
                Assert.Equal(totalAssets, filesAfterRun2.Length);
                Assert.DoesNotContain(filesAfterRun2, f => Path.GetFileNameWithoutExtension(f).EndsWith("_2", StringComparison.Ordinal));

                // Run 3: Corrupt 1 file, truncate 1 file, delete 1 file -> ONLY those 3 re-exported atomically with zero duplicates.
                string corruptPath = Path.Combine(outDir, run2.Manifest.Entries[10].OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                string truncPath = Path.Combine(outDir, run2.Manifest.Entries[20].OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                string delPath = Path.Combine(outDir, run2.Manifest.Entries[30].OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                File.WriteAllText(corruptPath, "CORRUPTED_DATA");
                File.WriteAllBytes(truncPath, Array.Empty<byte>());
                File.Delete(delPath);

                var run3 = new BatchExportEngine(manager, preset).Execute(new BatchExportRequest
                {
                    InputPath = tempDir,
                    OutputDirectory = outDir
                });

                Assert.Equal(ExportOutcomeStatus.Completed, run3.OutcomeStatus);
                Assert.Equal(3, run3.Manifest.Summary.ExportedCount);
                Assert.Equal(totalAssets - 3, run3.Manifest.Summary.ResumedSkippedCount);
                Assert.Equal(totalAssets, Directory.GetFiles(Path.Combine(outDir, "TextAsset")).Length);
                Assert.Equal(run2.Manifest.Entries[10].Sha256, BatchExportManifest.ComputeFileSha256(corruptPath));
                Assert.Equal(run2.Manifest.Entries[20].Sha256, BatchExportManifest.ComputeFileSha256(truncPath));
                Assert.Equal(run2.Manifest.Entries[30].Sha256, BatchExportManifest.ComputeFileSha256(delPath));

                // Run 4: Mutate a single source asset payload -> SourceSha256 mismatch triggers re-export of ONLY that asset!
                var mutatedObj = (TextAsset)manager.assetsFileList[0].Objects[5];
                mutatedObj.m_Script = Encoding.UTF8.GetBytes("UPDATED_SOURCE_PAYLOAD_CONTENT");

                var run4 = new BatchExportEngine(manager, preset).Execute(new BatchExportRequest
                {
                    InputPath = tempDir,
                    OutputDirectory = outDir
                });

                Assert.Equal(ExportOutcomeStatus.Completed, run4.OutcomeStatus);
                Assert.Equal(1, run4.Manifest.Summary.ExportedCount);
                Assert.Equal(totalAssets - 1, run4.Manifest.Summary.ResumedSkippedCount);
                Assert.Equal(totalAssets, Directory.GetFiles(Path.Combine(outDir, "TextAsset")).Length);
                Assert.NotEqual(run2.Manifest.Entries[5].SourceSha256, run4.Manifest.Entries[5].SourceSha256);
                Assert.NotEqual(run2.Manifest.Entries[5].Sha256, run4.Manifest.Entries[5].Sha256);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 3. Structured Sprite & SpriteAtlas Metadata Export (JSON, CSV, TexturePacker JSON)
        // ------------------------------------------------------------------

        [Fact]
        public void SpriteAtlasMetadata_CapturesFullMetadata_ExportsJsonCsvTexturePacker_AndIntegratesWithBatchExport()
        {
            SpriteHelper.ClearAtlasCache();
            string tempDir = CreateTempDir("sprite_structured");
            try
            {
                // Part A: Rich synthetic SpriteAtlas with 9-slice border, pivot, physics shapes, bones, secondary textures, alpha texture, scale variants.
                var assetsFile = CreateMinimalSerializedFile("ui_rich_atlas.assets");
                var rgba = CreateSolidRgba(16, 16, r: 40, g: 160, b: 220, a: 255);
                var atlasTex = CreateSyntheticTexture(16, 16, TextureFormat.RGBA32, new ResourceReader(rgba), pathId: 100, assetsFile);
                atlasTex.m_Name = "UIAtlasPage0";
                assetsFile.AddObject(atlasTex);

                var alphaBytes = Enumerable.Repeat((byte)200, 16 * 16).ToArray();
                var alphaTex = CreateSyntheticTexture(16, 16, TextureFormat.Alpha8, new ResourceReader(alphaBytes), pathId: 101, assetsFile);
                alphaTex.m_Name = "UIAtlasPage0_Alpha";
                assetsFile.AddObject(alphaTex);

                var normalTex = CreateSyntheticTexture(16, 16, TextureFormat.RGBA32, new ResourceReader(rgba), pathId: 102, assetsFile);
                normalTex.m_Name = "UIAtlasPage0_Normal";
                assetsFile.AddObject(normalTex);

                var keyA = new KeyValuePair<Guid, long>(Guid.NewGuid(), 10L);
                var keyB = new KeyValuePair<Guid, long>(Guid.NewGuid(), 20L);

                var atlasDataA = CreateSpriteAtlasData(assetsFile, atlasTex.m_PathID, 0, 0, 8, 8, new Vector2(1f, 2f), new Vector2(0.5f, 0.5f), downscale: 1f);
                atlasDataA.alphaTexture = new PPtr<Texture2D>(0, alphaTex.m_PathID, assetsFile);
                atlasDataA.uvTransform = new Vector4(1f, 0f, 1f, 0f);
                atlasDataA.secondaryTextures = new[]
                {
                    CreateSecondarySpriteTexture("_NormalMap", assetsFile, normalTex.m_PathID)
                };

                var atlasDataB = CreateSpriteAtlasData(assetsFile, atlasTex.m_PathID, 8, 0, 8, 8, Vector2.Zero, Vector2.Zero, downscale: 0.5f);

                var atlas = (SpriteAtlas)RuntimeHelpers.GetUninitializedObject(typeof(SpriteAtlas));
                atlas.m_Name = "RichUiAtlas";
                atlas.m_PathID = 500;
                atlas.type = ClassIDType.SpriteAtlas;
                atlas.assetsFile = assetsFile;
                atlas.m_IsVariant = true;
                atlas.m_RenderDataMap = new Dictionary<KeyValuePair<Guid, long>, SpriteAtlasData>
                {
                    [keyA] = atlasDataA,
                    [keyB] = atlasDataB
                };
                assetsFile.AddObject(atlas);

                var spriteA = CreateLinkedSprite(assetsFile, atlasTex.m_PathID, 0, 0, 8, 8, "Button_NineSlice");
                spriteA.m_PathID = 501;
                spriteA.m_Rect = CreateRectf(0, 0, 12, 10);
                spriteA.m_Border = new Vector4(2, 3, 4, 5);
                spriteA.m_Pivot = new Vector2(0.25f, 0.75f);
                spriteA.m_PixelsToUnits = 100f;
                spriteA.m_Extrude = 2;
                spriteA.m_IsPolygon = true;
                spriteA.m_RenderDataKey = keyA;
                spriteA.m_SpriteAtlas = new PPtr<SpriteAtlas>(0, atlas.m_PathID, assetsFile);
                spriteA.m_AtlasTags = new[] { "HUD", "Buttons" };
                spriteA.m_PhysicsShape = new[]
                {
                    new[] { new Vector2(0f, 0f), new Vector2(8f, 0f), new Vector2(8f, 8f), new Vector2(0f, 8f) }
                };
                var bone = (SpriteBone)RuntimeHelpers.GetUninitializedObject(typeof(SpriteBone));
                bone.name = "RootBone";
                bone.parentId = -1;
                bone.length = 4.5f;
                bone.position = new Vector3(1f, 2f, 0f);
                bone.rotation = new Quaternion(0f, 0f, 0f, 1f);
                spriteA.m_Bones = new[] { bone };
                assetsFile.AddObject(spriteA);

                var spriteB = CreateLinkedSprite(assetsFile, atlasTex.m_PathID, 8, 0, 8, 8, "Icon_Badge");
                spriteB.m_PathID = 502;
                spriteB.m_Rect = CreateRectf(0, 0, 8, 8);
                spriteB.m_Border = Vector4.Zero;
                spriteB.m_Pivot = new Vector2(0.5f, 0.5f);
                spriteB.m_PixelsToUnits = 100f;
                spriteB.m_RenderDataKey = keyB;
                spriteB.m_SpriteAtlas = new PPtr<SpriteAtlas>(0, atlas.m_PathID, assetsFile);
                spriteB.m_AtlasTags = new[] { "HUD" };
                assetsFile.AddObject(spriteB);

                atlas.m_PackedSprites = new[]
                {
                    new PPtr<Sprite>(0, spriteA.m_PathID, assetsFile),
                    new PPtr<Sprite>(0, spriteB.m_PathID, assetsFile)
                };

                string directOut = Path.Combine(tempDir, "direct");
                var batchRes = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(
                    atlas,
                    directOut,
                    new SpriteAtlasExportOptions
                    {
                        ImageFormat = ImageFormat.Png,
                        ExportImages = true,
                        ExportManifestJson = true,
                        ExportCsv = true,
                        ExportTexturePackerJson = true,
                        ComputeImageChecksums = true
                    });

                Assert.Equal(2, batchRes.TotalSprites);
                Assert.Equal(2, batchRes.ExportedImages);
                Assert.Equal(0, batchRes.FailedImages);
                Assert.True(File.Exists(batchRes.ManifestPath));
                Assert.True(File.Exists(batchRes.CsvPath));
                Assert.True(File.Exists(batchRes.TexturePackerJsonPath));

                // Verify complete structured fields including pages, scale variants, physics shapes, bones, and image SHA-256!
                Assert.True(batchRes.Manifest.IsVariant);
                Assert.Single(batchRes.Manifest.AtlasPages);
                Assert.Equal(2, batchRes.Manifest.AtlasPages[0].SpriteCount);
                Assert.Equal(16, batchRes.Manifest.AtlasPages[0].Width);
                Assert.Contains(0.5f, batchRes.Manifest.ScaleVariants);
                Assert.Contains(1.0f, batchRes.Manifest.ScaleVariants);

                var recA = batchRes.Manifest.Sprites.Single(s => s.Name == "Button_NineSlice");
                Assert.Equal(new SpriteBorderMetadata(2, 3, 4, 5), recA.Border);
                Assert.Equal(new Vector2Metadata(0.25f, 0.75f), recA.Pivot);
                Assert.True(recA.IsPolygon);
                Assert.Equal(0, recA.AtlasPageIndex);
                Assert.NotNull(recA.TextureReference);
                Assert.Equal(16, recA.TextureReference!.Width);
                Assert.NotNull(recA.AlphaTextureReference);
                Assert.Single(recA.SecondaryTextures);
                Assert.Single(recA.PhysicsShapes);
                Assert.Equal(4, recA.PhysicsShapes[0].Count);
                Assert.Single(recA.Bones);
                Assert.Equal("RootBone", recA.Bones[0].Name);
                Assert.False(string.IsNullOrEmpty(recA.ExportedImageFile));
                Assert.Equal(64, recA.ExportedImageSha256?.Length);
                Assert.Equal(
                    BatchExportManifest.ComputeFileSha256(Path.Combine(directOut, recA.ExportedImageFile!)),
                    recA.ExportedImageSha256);

                // Verify CSV structure.
                string[] csvLines = File.ReadAllLines(batchRes.CsvPath!);
                Assert.Equal(3, csvLines.Length); // header + 2 sprites
                Assert.Contains("exportedImageSha256", csvLines[0], StringComparison.Ordinal);
                Assert.Contains("Button_NineSlice", csvLines[1] + csvLines[2], StringComparison.Ordinal);

                // Verify TexturePacker JSON Hash structure.
                using (var tpDoc = JsonDocument.Parse(File.ReadAllText(batchRes.TexturePackerJsonPath!)))
                {
                    var root = tpDoc.RootElement;
                    Assert.Equal(2, root.GetProperty("frames").EnumerateObject().Count());
                    var meta = root.GetProperty("meta");
                    Assert.Equal("AssetStudio", meta.GetProperty("app").GetString());
                    Assert.Equal("RichUiAtlas", meta.GetProperty("atlasName").GetString());
                    Assert.Equal(1, meta.GetProperty("pageCount").GetInt32());
                }

                // Part B: BatchExportEngine integration on real Unity 2022.3 sprites fixture with sprite-atlas-structured preset!
                string realSpriteOut = Path.Combine(tempDir, "batch-real-sprites");
                var spritePreset = ExportPreset.CreateSpriteAtlasStructured();
                using (var mgr = LoadFixture("2022.3/StandaloneWindows64/sprites"))
                {
                    var run1 = BatchExportUseCases.ExecuteBatchExport(mgr, spritePreset, new BatchExportRequest
                    {
                        InputPath = UnityFixtureCorpus.File("2022.3/StandaloneWindows64/sprites"),
                        OutputDirectory = realSpriteOut
                    });

                    Assert.Equal(ExportOutcomeStatus.Completed, run1.OutcomeStatus);
                    Assert.True(run1.Manifest.Summary.ExportedCount > 0);
                    Assert.True(run1.Manifest.Summary.CompanionArtifactCount > 0);
                    Assert.Contains(run1.Manifest.Entries, e => e.AssetType == "SpriteAtlas" && e.Status == BatchEntryStatus.Exported);
                    Assert.Contains(run1.Manifest.Entries.SelectMany(e => e.CompanionArtifacts ?? new List<BatchCompanionArtifact>()),
                        a => a.Kind == "SpriteAtlasCsv");
                    Assert.Contains(run1.Manifest.Entries.SelectMany(e => e.CompanionArtifacts ?? new List<BatchCompanionArtifact>()),
                        a => a.Kind == "SpriteAtlasTexturePackerJson");

                    // Resume run must skip everything cleanly (verifying primary + companion CSV/TP/PNG artifacts!).
                    var run2 = BatchExportUseCases.ExecuteBatchExport(mgr, spritePreset, new BatchExportRequest
                    {
                        InputPath = UnityFixtureCorpus.File("2022.3/StandaloneWindows64/sprites"),
                        OutputDirectory = realSpriteOut
                    });
                    Assert.Equal(0, run2.Manifest.Summary.ExportedCount);
                    Assert.Equal(run1.Manifest.Summary.ExportedCount, run2.Manifest.Summary.ResumedSkippedCount);
                }
            }
            finally
            {
                SpriteHelper.ClearAtlasCache();
                TryDeleteDir(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 4. Automatic Post-Export Validation for GLB, glTF, FBX + Corruption Detection
        // ------------------------------------------------------------------

        [Fact]
        public void BatchExportEngine_AutomaticPostExportValidation_ValidatesGlbGltfFbx_AndDetectsCorruption()
        {
            string tempDir = CreateTempDir("model_validation");
            try
            {
                string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");

                // Test GLB, glTF, and FBX validated presets through BatchExportEngine on real Unity fixture meshes!
                var formatProfiles = new[]
                {
                    (Format: ModelExportFormat.Glb, Profile: ModelExportProfile.GameEngineGodot.Name, SubDir: "glb"),
                    (Format: ModelExportFormat.Gltf, Profile: ModelExportProfile.VisualizationWebGltf.Name, SubDir: "gltf"),
                    (Format: ModelExportFormat.Fbx, Profile: ModelExportProfile.ModelingBlender.Name, SubDir: "fbx")
                };

                foreach (var fp in formatProfiles)
                {
                    string outDir = Path.Combine(tempDir, fp.SubDir);
                    var preset = ExportPreset.CreateDefault();
                    preset.Format.ModelFormat = fp.Format;
                    preset.Format.ModelProfileName = fp.Profile;
                    preset.Format.ValidateModels = true;
                    preset.Filter.IncludeTypes.Add(ClassIDType.Mesh);

                    using var mgr = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                    var result = BatchExportUseCases.ExecuteBatchExport(mgr, preset, new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = outDir
                    });

                    Assert.Equal(ExportOutcomeStatus.Completed, result.OutcomeStatus);
                    Assert.True(result.Manifest.Summary.ModelsValidatedCount > 0, $"Expected validated models for {fp.Format}.");
                    Assert.Equal(result.Manifest.Summary.ModelsValidatedCount, result.Manifest.Summary.ModelsValidCount);
                    Assert.Equal(0, result.Manifest.Summary.ModelsInvalidCount);

                    var validatedEntry = result.Manifest.Entries.First(e => e.ModelValidation != null);
                    Assert.True(validatedEntry.ModelValidation!.IsValid);
                    Assert.Equal(0, validatedEntry.ModelValidation.ErrorCount);
                    Assert.True(validatedEntry.ModelValidation.MeshCount > 0);
                    Assert.True(validatedEntry.ModelValidation.TriangleCount > 0);

                    // Intentionally corrupt the exported model file and confirm validator catches it!
                    string exportedModelFull = Path.Combine(outDir, validatedEntry.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                    string corruptedCopy = exportedModelFull + ".corrupted" + Path.GetExtension(exportedModelFull);
                    byte[] raw = File.ReadAllBytes(exportedModelFull);
                    Array.Fill(raw, (byte)0xFF, 0, Math.Min(32, raw.Length));
                    File.WriteAllBytes(corruptedCopy, raw);

                    var corruptValidation = BatchExportUseCases.ValidateModelFile(corruptedCopy, fp.Format);
                    Assert.False(corruptValidation.IsValid);
                    Assert.True(corruptValidation.ErrorCount > 0);
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 5. Honest USD Capability Evaluation + Streaming USDA / USDZ Export +
        //    UsdFormatValidator (STORE Method 0 & Exact 64-Byte Payload Alignment)
        // ------------------------------------------------------------------

        [Fact]
        public void UsdInterop_HonestCapabilityAssessment_StreamingUsdaUsdzExport_AndStrict64ByteAlignmentValidation()
        {
            string tempDir = CreateTempDir("usd_interop");
            try
            {
                // A. Rigged + animated + blendshape + custom shader scene -> honest assessment flags unsupported features!
                var complexScene = BuildSyntheticScene(includeRigAnimAndCustomShader: true);
                var complexAssessment = BatchExportUseCases.AssessUsdCapabilities(complexScene, "USDZ");

                Assert.False(complexAssessment.CanExportWithoutDataLoss);
                Assert.False(complexAssessment.RecommendedForProduction);
                Assert.True(complexAssessment.PresentUnsupportedCount >= 5);
                Assert.Contains(complexAssessment.ExpectedLosses, l => l.FormatLimit == "UsdSkelNotSupported");
                Assert.Contains(complexAssessment.ExpectedLosses, l => l.FormatLimit == "UsdBlendShapesNotSupported");
                Assert.Contains(complexAssessment.ExpectedLosses, l => l.FormatLimit == "UsdTimeSamplesNotSupported");
                Assert.Contains(complexAssessment.ExpectedLosses, l => l.FormatLimit == "UsdCustomShaderNotSupported");
                Assert.Contains(complexAssessment.ExpectedLosses, l => l.FormatLimit == "UsdCamerasNotSupported");
                Assert.Contains(complexAssessment.ExpectedLosses, l => l.FormatLimit == "UsdLightsNotSupported");

                // B. Clean static PBR mesh scene -> honest assessment reports Supported & Recommended!
                var staticScene = BuildSyntheticScene(includeRigAnimAndCustomShader: false);
                var staticAssessment = BatchExportUseCases.AssessUsdCapabilities(staticScene, "USDZ");
                Assert.True(staticAssessment.RecommendedForProduction);
                Assert.Equal(0, staticAssessment.PresentUnsupportedCount);

                // C. Export USDA via ModelInterchangeExporter -> validate structure + determinism.
                string usdaA = Path.Combine(tempDir, "usda_a", "model.usda");
                string usdaB = Path.Combine(tempDir, "usda_b", "model.usda");
                var usdaRepA = ModelInterchangeExporter.Export(complexScene, usdaA, ModelExportProfile.VisualizationUsda);
                var usdaRepB = ModelInterchangeExporter.Export(complexScene, usdaB, ModelExportProfile.VisualizationUsda);

                Assert.True(usdaRepA.IsValid, string.Join("; ", usdaRepA.UsdValidation?.Errors ?? new List<string>()));
                Assert.NotNull(usdaRepA.UsdValidation);
                Assert.False(usdaRepA.UsdValidation!.IsUsdzPackage);
                Assert.Equal("Y", usdaRepA.UsdValidation.UpAxis);
                Assert.Equal("Root", usdaRepA.UsdValidation.DefaultPrim);
                Assert.True(usdaRepA.UsdValidation.MeshCount >= 1);
                Assert.True(usdaRepA.UsdValidation.MaterialCount >= 1);
                Assert.True(usdaRepA.HasFormatLosses);
                Assert.Equal(usdaRepA.Sha256Hex, usdaRepB.Sha256Hex);
                Assert.Equal(File.ReadAllBytes(usdaA), File.ReadAllBytes(usdaB));

                // D. Export USDZ via ModelInterchangeExporter -> strict STORE=0, 64-byte alignment, CRC-32, first entry .usda, determinism!
                string usdzA = Path.Combine(tempDir, "usdz_a", "model.usdz");
                string usdzB = Path.Combine(tempDir, "usdz_b", "model.usdz");
                var usdzRepA = ModelInterchangeExporter.Export(complexScene, usdzA, ModelExportProfile.VisualizationUsdz);
                var usdzRepB = ModelInterchangeExporter.Export(complexScene, usdzB, ModelExportProfile.VisualizationUsdz);

                Assert.True(usdzRepA.IsValid, string.Join("; ", usdzRepA.UsdValidation?.Errors ?? new List<string>()));
                var val = usdzRepA.UsdValidation!;
                Assert.True(val.IsUsdzPackage);
                Assert.True(val.AllEntriesUncompressed);
                Assert.True(val.AllEntries64ByteAligned);
                Assert.EndsWith(".usda", val.FirstEntryName, StringComparison.OrdinalIgnoreCase);
                Assert.True(val.EntryCount >= 2); // root .usda + embedded PNG texture
                Assert.Equal(1, val.TextureEntryCount);
                Assert.All(val.Entries, entry =>
                {
                    Assert.Equal(0, entry.CompressionMethod);
                    Assert.True(entry.Is64ByteAligned, $"Entry '{entry.Name}' offset {entry.DataPayloadOffset} not 64-byte aligned.");
                    Assert.Equal(0L, entry.DataPayloadOffset % 64L);
                    Assert.True(entry.Crc32Valid);
                });
                Assert.Equal(usdzRepA.Sha256Hex, usdzRepB.Sha256Hex);
                Assert.Equal(File.ReadAllBytes(usdzA), File.ReadAllBytes(usdzB));

                // E. Negative validator checks:
                //    1) Corrupted byte in USDZ payload fails CRC-32.
                string badCrcUsdz = Path.Combine(tempDir, "bad_crc.usdz");
                byte[] usdzBytes = File.ReadAllBytes(usdzA);
                int flipIdx = (int)val.Entries[0].DataPayloadOffset + 5;
                usdzBytes[flipIdx] ^= 0x55;
                File.WriteAllBytes(badCrcUsdz, usdzBytes);
                var badCrcRes = UsdFormatValidator.ValidateUsdzFile(badCrcUsdz);
                Assert.False(badCrcRes.IsValid);
                Assert.Contains(badCrcRes.Errors, e => e.Contains("CRC-32", StringComparison.OrdinalIgnoreCase));

                //    2) Standard DEFLATE-compressed / unaligned .zip fails USDZ validation!
                string deflatedZip = Path.Combine(tempDir, "deflated.usdz");
                using (var z = ZipFile.Open(deflatedZip, ZipArchiveMode.Create))
                {
                    var e = z.CreateEntry("scene.usda", CompressionLevel.Optimal);
                    using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
                    sw.Write("#usda 1.0\ndef Xform \"Root\" {}\n");
                }
                var deflatedRes = UsdFormatValidator.ValidateUsdzFile(deflatedZip);
                Assert.False(deflatedRes.IsValid);
                Assert.False(deflatedRes.AllEntriesUncompressed);

                // F. CLI --assess-usd and --model-format usdz on real Unity fixture!
                string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                using (var assessOut = new StringWriter())
                using (var assessErr = new StringWriter())
                {
                    int code = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--assess-usd",
                        "--json"
                    }, assessOut, assessErr);

                    Assert.Equal(CliRunner.ExitSuccess, code);
                    using var doc = JsonDocument.Parse(assessOut.ToString());
                    Assert.Equal("USDZ", doc.RootElement.GetProperty("targetFormat").GetString());
                    Assert.True(doc.RootElement.GetProperty("features").GetArrayLength() >= 10);
                }

                string cliUsdzOutDir = Path.Combine(tempDir, "cli-usdz");
                using (var runOut = new StringWriter())
                using (var runErr = new StringWriter())
                {
                    int code = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--output", cliUsdzOutDir,
                        "--preset", "interchange-usdz-evaluation",
                        "--type", "Mesh",
                        "--json"
                    }, runOut, runErr);

                    Assert.Equal(CliRunner.ExitSuccess, code);
                    using var doc = JsonDocument.Parse(runOut.ToString());
                    var summary = doc.RootElement.GetProperty("summary");
                    Assert.True(summary.GetProperty("modelsValidatedCount").GetInt32() > 0);
                    Assert.Equal(
                        summary.GetProperty("modelsValidatedCount").GetInt32(),
                        summary.GetProperty("modelsValidCount").GetInt32());
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 6. BatchExportPresetViewModel Headless Pure-MVVM Tests
        // ------------------------------------------------------------------

        [Fact]
        public async Task BatchExportPresetViewModel_HeadlessLifecycle_EditSaveImportExportAssessAndExecuteResume()
        {
            string tempDir = CreateTempDir("vm_headless");
            try
            {
                string libDir = Path.Combine(tempDir, "presets");
                string outDir = Path.Combine(tempDir, "vm-export");
                string exportedPresetFile = Path.Combine(tempDir, "exported-preset.json");

                using var manager = CreateSyntheticTextAssetManager(12, payloadSalt: "vm");
                using var vm = new BatchExportPresetViewModel(
                    assetsManagerProvider: () => manager,
                    presetDirectory: libDir);

                Assert.True(vm.Presets.Count >= 7);
                Assert.True(vm.IsSelectedPresetBuiltIn);
                Assert.False(vm.CanSaveCurrentPreset);
                Assert.False(vm.CanDeleteSelectedPreset);

                // Clone built-in preset, customize options, confirm live fingerprint updates.
                string fpBefore = vm.OptionsFingerprint;
                vm.CloneSelectedPresetCommand.Execute();
                Assert.False(vm.IsSelectedPresetBuiltIn);
                vm.PresetName = "vm-custom-run";
                vm.DirectoryLayout = ExportDirectoryLayout.Flat;
                vm.CollisionPolicy = ExportCollisionPolicy.PathIdSuffix;
                vm.ExportSpriteAtlasMetadata = true;
                vm.ExportSpriteMetadataCsv = true;
                vm.ExportSpriteMetadataTexturePacker = true;
                vm.SetIncludeTypes(new[] { ClassIDType.TextAsset });

                Assert.NotEqual(fpBefore, vm.OptionsFingerprint);
                Assert.True(vm.IsPresetValid);
                Assert.True(vm.CanSaveCurrentPreset);
                vm.SavePresetCommand.Execute();

                Assert.Contains(vm.Presets, p => p.Name == "vm-custom-run" && !p.IsBuiltIn);
                Assert.True(vm.CanDeleteSelectedPreset);

                // Export preset JSON & import back via injectable picker delegates.
                vm.PickExportPresetFileAsync = (_, _) => Task.FromResult<string?>(exportedPresetFile);
                await vm.ExportPresetCommand.ExecuteAsync();
                Assert.True(File.Exists(exportedPresetFile));

                vm.DeleteSelectedPresetCommand.Execute();
                Assert.DoesNotContain(vm.Presets, p => p.Name == "vm-custom-run");

                vm.PickImportPresetFileAsync = _ => Task.FromResult<string?>(exportedPresetFile);
                await vm.ImportPresetCommand.ExecuteAsync();
                Assert.Contains(vm.Presets, p => p.Name == "vm-custom-run");

                // USD capability assessment command.
                await vm.AssessUsdCapabilitiesCommand.ExecuteAsync();
                Assert.NotNull(vm.UsdAssessment);
                Assert.False(string.IsNullOrWhiteSpace(vm.UsdAssessmentSummary));

                // Execute batch export and then resume headlessly!
                vm.OutputDirectory = outDir;
                Assert.True(vm.CanExecuteBatchExport);
                await vm.ExecuteBatchExportCommand.ExecuteAsync();
                Assert.NotNull(vm.LastResult);
                Assert.Equal(ExportOutcomeStatus.Completed, vm.LastResult!.OutcomeStatus);
                Assert.Equal(12, vm.LastResult.Manifest.Summary.ExportedCount);
                Assert.Equal(100.0, vm.ProgressPercent);

                await vm.ResumeBatchExportCommand.ExecuteAsync();
                Assert.Equal(0, vm.LastResult!.Manifest.Summary.ExportedCount);
                Assert.Equal(12, vm.LastResult.Manifest.Summary.ResumedSkippedCount);

                // Pure-MVVM check: BatchExportPresetViewModel.cs must have zero Avalonia imports.
                string repoRoot = LocateRepoRoot();
                string vmSource = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "BatchExportPresetViewModel.cs"));
                Assert.DoesNotContain("using Avalonia", vmSource, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // 7. ComputeShader Batch Export & Large-Mesh Streaming USDZ Validation
        // ------------------------------------------------------------------

        [Fact]
        public void BatchExportEngine_SupportsComputeShader_ExportsComputeAndMetadataCompanion_AndResumesCleanly()
        {
            Assert.Contains(ClassIDType.ComputeShader, BatchExportEngine.AllSupportedTypes);
            Assert.Contains(ClassIDType.SpriteAtlas, BatchExportEngine.AllSupportedTypes);

            string tempDir = CreateTempDir("compute_batch");
            try
            {
                byte[] objectBytes;
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    byte[] nameBytes = Encoding.UTF8.GetBytes("ParticleSim");
                    bw.Write(nameBytes.Length);
                    bw.Write(nameBytes);
                    int pad = (4 - (nameBytes.Length & 3)) & 3;
                    for (int p = 0; p < pad; p++) bw.Write((byte)0);
                    bw.Write(0); // 0 variants (include-only compute shader)
                    objectBytes = ms.ToArray();
                }

                using var backingStream = new MemoryStream(objectBytes, writable: false);
                using var fileReader = new FileReader("compute_test.assets", backingStream)
                {
                    Endian = EndianType.LittleEndian
                };

                var sf = CreateMinimalSerializedFile("compute_test.assets");
                sf.reader = fileReader;
                sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
                var objInfo = new ObjectInfo
                {
                    byteStart = 0,
                    byteSize = (uint)objectBytes.Length,
                    classID = (int)ClassIDType.ComputeShader,
                    m_PathID = 9001L
                };
                sf.ObjectInfoDic[objInfo.m_PathID] = objInfo;

                var objReader = new ObjectReader(fileReader, sf, objInfo);
                var computeShader = new ComputeShader(objReader);
                sf.AddObject(computeShader);

                using var manager = new AssetsManager();
                manager.assetsFileList.Add(sf);

                var preset = ExportPreset.CreateDefault();
                preset.Filter.IncludeTypes.Add(ClassIDType.ComputeShader);

                string outDir = Path.Combine(tempDir, "out");
                var run1 = BatchExportUseCases.ExecuteBatchExport(manager, preset, new BatchExportRequest
                {
                    InputPath = tempDir,
                    OutputDirectory = outDir
                });

                Assert.Equal(ExportOutcomeStatus.Completed, run1.OutcomeStatus);
                Assert.Equal(1, run1.Manifest.Summary.ExportedCount);
                var entry = Assert.Single(run1.Manifest.Entries);
                Assert.Equal("ComputeShader", entry.AssetType);
                Assert.EndsWith(".compute", entry.OutputRelativePath, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(64, entry.SourceSha256.Length);
                Assert.Equal(64, entry.Sha256.Length);
                Assert.NotNull(entry.CompanionArtifacts);
                Assert.Contains(entry.CompanionArtifacts!, c => c.Kind == "ComputeShaderMetadataJson");

                string computeFile = Path.Combine(outDir, entry.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(computeFile));
                Assert.Contains("ParticleSim", File.ReadAllText(computeFile), StringComparison.Ordinal);

                // Resume run must verify both .compute and .metadata.json and skip without duplication.
                var run2 = BatchExportUseCases.ExecuteBatchExport(manager, preset, new BatchExportRequest
                {
                    InputPath = tempDir,
                    OutputDirectory = outDir
                });
                Assert.Equal(0, run2.Manifest.Summary.ExportedCount);
                Assert.Equal(1, run2.Manifest.Summary.ResumedSkippedCount);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void UsdaAndUsdzWriters_StreamLargeFlatMeshWithoutArtificialLimits_AndPassStrictValidator()
        {
            string tempDir = CreateTempDir("usd_large_stream");
            try
            {
                const int gridSize = 100; // 10,201 vertices, 20,000 triangles
                int vertsPerRow = gridSize + 1;
                int vertexCount = vertsPerRow * vertsPerRow;
                int triCount = gridSize * gridSize * 2;

                var positions = new float[vertexCount * 3];
                var normals = new float[vertexCount * 3];
                var uvs = new float[vertexCount * 2];
                for (int z = 0; z < vertsPerRow; z++)
                {
                    for (int x = 0; x < vertsPerRow; x++)
                    {
                        int v = z * vertsPerRow + x;
                        positions[v * 3] = x * 0.1f;
                        positions[v * 3 + 1] = MathF.Sin(x * 0.2f) * MathF.Cos(z * 0.2f);
                        positions[v * 3 + 2] = z * 0.1f;
                        normals[v * 3 + 1] = 1f;
                        uvs[v * 2] = (float)x / gridSize;
                        uvs[v * 2 + 1] = (float)z / gridSize;
                    }
                }

                var indices = new int[triCount * 3];
                int cursor = 0;
                for (int z = 0; z < gridSize; z++)
                {
                    for (int x = 0; x < gridSize; x++)
                    {
                        int v00 = z * vertsPerRow + x;
                        int v10 = v00 + 1;
                        int v01 = v00 + vertsPerRow;
                        int v11 = v01 + 1;
                        indices[cursor++] = v00; indices[cursor++] = v01; indices[cursor++] = v10;
                        indices[cursor++] = v10; indices[cursor++] = v01; indices[cursor++] = v11;
                    }
                }

                var root = new ImportedFrame { Name = "TerrainRoot", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
                var meshFrame = new ImportedFrame { Name = "GridMesh", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
                root.AddChild(meshFrame);

                var mesh = new ImportedMesh
                {
                    Path = meshFrame.Path,
                    SourceMeshName = "GridMesh",
                    GeometryKey = "grid_mesh_flat",
                    TargetFrame = meshFrame,
                    hasNormal = true,
                    hasUV = new[] { true, false, false, false, false, false, false, false }
                };
                mesh.SetFlatData(new ImportedFlatMeshData
                {
                    VertexCount = vertexCount,
                    Positions = positions,
                    Normals = normals,
                    Uvs = new float[]?[] { uvs },
                    Indices = indices,
                    Submeshes = new[]
                    {
                        new ImportedFlatSubmesh { Material = "TerrainMat", IndexOffset = 0, IndexCount = indices.Length }
                    }
                });

                var imported = new SyntheticImported
                {
                    RootFrame = root,
                    MeshList = new List<ImportedMesh> { mesh },
                    MaterialList = new List<ImportedMaterial>
                    {
                        new()
                        {
                            Name = "TerrainMat",
                            Diffuse = new Color(0.4f, 0.7f, 0.3f, 1f),
                            Roughness = 0.8f,
                            Metallic = 0f,
                            Textures = new List<ImportedMaterialTexture> { new() { Name = "TerrainAlbedo.png", Dest = 0 } }
                        }
                    },
                    TextureList = new List<ImportedTexture>
                    {
                        new(CreateTinyPngBytes(90, 170, 70, 255), "TerrainAlbedo.png")
                    }
                };

                string usdzPath = Path.Combine(tempDir, "large_terrain.usdz");
                var report = ModelInterchangeExporter.Export(imported, usdzPath, ModelExportProfile.VisualizationUsdz);

                Assert.True(report.IsValid, string.Join("; ", report.UsdValidation?.Errors ?? new List<string>()));
                Assert.True(mesh.HasFlatData); // Streaming writer must NOT materialize legacy VertexList!
                Assert.Equal(vertexCount, report.ExportedSummary.VertexCount);
                Assert.Equal(triCount, report.ExportedSummary.TriangleCount);
                Assert.True(report.UsdValidation!.AllEntriesUncompressed);
                Assert.True(report.UsdValidation.AllEntries64ByteAligned);
                Assert.All(report.UsdValidation.Entries, e => Assert.Equal(0L, e.DataPayloadOffset % 64L));
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static AssetsManager CreateSyntheticTextAssetManager(int count, string payloadSalt)
        {
            var manager = new AssetsManager();
            var file = CreateMinimalSerializedFile("synthetic_batch.assets");
            for (int i = 0; i < count; i++)
            {
                var ta = (TextAsset)RuntimeHelpers.GetUninitializedObject(typeof(TextAsset));
                ta.m_Name = $"doc_{i:D4}";
                ta.m_PathID = 1000L + i;
                ta.type = ClassIDType.TextAsset;
                ta.assetsFile = file;
                ta.m_Script = Encoding.UTF8.GetBytes($"Synthetic asset #{i} salt={payloadSalt} data={new string((char)('a' + (i % 26)), 256)}");
                file.AddObject(ta);
            }

            manager.assetsFileList.Add(file);
            return manager;
        }

        private static AssetsManager LoadFixture(string relativeFixturePath)
        {
            string fixturePath = UnityFixtureCorpus.File(relativeFixturePath);
            Assert.True(File.Exists(fixturePath), $"Missing Unity fixture: {fixturePath}");

            var manager = new AssetsManager
            {
                LazyLoading = false,
                ReportInputFailures = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false
            };
            manager.LoadFiles(fixturePath);
            return manager;
        }

        private static SyntheticImported BuildSyntheticScene(bool includeRigAnimAndCustomShader)
        {
            var root = new ImportedFrame { Name = "SceneRoot", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            var meshFrame = new ImportedFrame { Name = "HeroProp", LocalPosition = new Vector3(0.5f, 1f, -0.25f), LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            root.AddChild(meshFrame);

            var mesh = new ImportedMesh
            {
                Path = meshFrame.Path,
                SourceMeshName = "HeroPropMesh",
                GeometryKey = "hero_prop_geo",
                TargetFrame = meshFrame,
                hasNormal = true,
                hasTangent = includeRigAnimAndCustomShader,
                hasColor = true,
                hasUV = new[] { true, true, false, false, false, false, false, false },
                VertexList = new List<ImportedVertex>
                {
                    new()
                    {
                        Vertex = new Vector3(0f, 0f, 0f),
                        Normal = new Vector3(0f, 0f, 1f),
                        Tangent = new Vector4(1f, 0f, 0f, 1f),
                        Color = new Color(1f, 0.2f, 0.2f, 1f),
                        UV = new[] { new[] { 0f, 0f }, new[] { 0f, 0f } }
                    },
                    new()
                    {
                        Vertex = new Vector3(1f, 0f, 0f),
                        Normal = new Vector3(0f, 0f, 1f),
                        Tangent = new Vector4(1f, 0f, 0f, 1f),
                        Color = new Color(0.2f, 1f, 0.2f, 1f),
                        UV = new[] { new[] { 1f, 0f }, new[] { 1f, 0f } }
                    },
                    new()
                    {
                        Vertex = new Vector3(0.5f, 1f, 0f),
                        Normal = new Vector3(0f, 0f, 1f),
                        Tangent = new Vector4(1f, 0f, 0f, 1f),
                        Color = new Color(0.2f, 0.2f, 1f, 1f),
                        UV = new[] { new[] { 0.5f, 1f }, new[] { 0.5f, 1f } }
                    }
                },
                SubmeshList = new List<ImportedSubmesh>
                {
                    new()
                    {
                        Material = "HeroPbrMat",
                        FaceList = new List<ImportedFace> { new() { VertexIndices = new[] { 0, 1, 2 } } }
                    }
                }
            };

            var mat = new ImportedMaterial
            {
                Name = "HeroPbrMat",
                Diffuse = new Color(0.85f, 0.75f, 0.65f, 1f),
                Metallic = 0.4f,
                Roughness = 0.35f,
                Ior = 1.5f,
                Textures = new List<ImportedMaterialTexture>
                {
                    new() { Name = "HeroAlbedo.png", Dest = 0, Scale = new Vector2(1f, 1f) }
                }
            };

            var scene = new SyntheticImported
            {
                RootFrame = root,
                MeshList = new List<ImportedMesh> { mesh },
                MaterialList = new List<ImportedMaterial> { mat },
                TextureList = new List<ImportedTexture>
                {
                    new(CreateTinyPngBytes(210, 150, 90, 255), "HeroAlbedo.png")
                }
            };

            if (includeRigAnimAndCustomShader)
            {
                var boneFrame = new ImportedFrame { Name = "Hips", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
                root.AddChild(boneFrame);
                mesh.BoneList = new List<ImportedBone> { new() { Path = boneFrame.Path, Matrix = new Matrix4x4 { M00 = 1f, M11 = 1f, M22 = 1f, M33 = 1f } } };
                mat.UnityShaderMetadata = new ImportedUnityShaderMetadata
                {
                    ShaderName = "Custom/ShaderGraphRim",
                    FloatProperties = new Dictionary<string, float> { ["_RimPower"] = 3.0f },
                    Keywords = new List<string> { "_CUSTOM_RIM" }
                };
                scene.MorphList.Add(new ImportedMorph
                {
                    Path = meshFrame.Path,
                    Channels = new List<ImportedMorphChannel> { new() { Name = "Smile" } }
                });
                var clip = new ImportedKeyframedAnimation { Name = "Idle", SampleRate = 30f };
                clip.FindTrack(boneFrame.Path).Translations.Add(new ImportedKeyframe<Vector3>(0f, Vector3.Zero));
                scene.AnimationList.Add(clip);
                scene.CameraList.Add(new ImportedCamera { Name = "MainCam", Path = root.Path });
                scene.LightList.Add(new ImportedLight { Name = "Sun", Path = root.Path });
            }

            return scene;
        }

        private static SerializedFile CreateMinimalSerializedFile(string fileName)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            typeof(SerializedFile)
                .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(sf, new object());
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.unityVersion = "2022.3.10f1";
            sf.version = new[] { 2022, 3, 10, 1 };
            sf.Objects = new List<Object>();
            sf.ObjectsDic = new Dictionary<long, Object>();
            sf.ObjectInfoDic = new CompactObjectInfoDictionary();
            sf.m_Externals = new List<FileIdentifier>();
            return sf;
        }

        private static Texture2D CreateSyntheticTexture(int width, int height, TextureFormat format, ResourceReader reader, long pathId, SerializedFile assetsFile)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = format;
            tex.m_MipCount = 1;
            tex.m_ImageCount = 1;
            tex.image_data = reader;
            tex.m_PathID = pathId;
            tex.type = ClassIDType.Texture2D;
            tex.assetsFile = assetsFile;
            tex.version = new[] { 2022, 3, 10, 1 };
            return tex;
        }

        private static Sprite CreateLinkedSprite(SerializedFile assetsFile, long texPathId, float x, float y, float w, float h, string name)
        {
            var sprite = (Sprite)RuntimeHelpers.GetUninitializedObject(typeof(Sprite));
            sprite.m_Name = name;
            sprite.type = ClassIDType.Sprite;
            sprite.assetsFile = assetsFile;
            sprite.version = new[] { 2022, 3, 10, 1 };
            sprite.m_Rect = CreateRectf(x, y, w, h);
            sprite.m_Pivot = new Vector2(0.5f, 0.5f);
            sprite.m_PixelsToUnits = 100f;
            sprite.m_AtlasTags = Array.Empty<string>();
            sprite.m_PhysicsShape = Array.Empty<Vector2[]>();
            sprite.m_Bones = Array.Empty<SpriteBone>();

            var rd = (SpriteRenderData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteRenderData));
            rd.texture = new PPtr<Texture2D>(0, texPathId, assetsFile);
            rd.textureRect = CreateRectf(x, y, w, h);
            rd.downscaleMultiplier = 1f;
            rd.settingsRaw = CreateSpriteSettings(packed: 1, SpritePackingMode.Rectangle, SpritePackingRotation.None, SpriteMeshType.Tight);
            sprite.m_RD = rd;
            return sprite;
        }

        private static SpriteAtlasData CreateSpriteAtlasData(
            SerializedFile assetsFile,
            long texPathId,
            float x,
            float y,
            float w,
            float h,
            Vector2 texRectOffset,
            Vector2 atlasRectOffset,
            float downscale)
        {
            var data = (SpriteAtlasData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteAtlasData));
            data.texture = new PPtr<Texture2D>(0, texPathId, assetsFile);
            data.textureRect = CreateRectf(x, y, w, h);
            data.textureRectOffset = texRectOffset;
            data.atlasRectOffset = atlasRectOffset;
            data.downscaleMultiplier = downscale;
            data.settingsRaw = CreateSpriteSettings(packed: 1, SpritePackingMode.Rectangle, SpritePackingRotation.None, SpriteMeshType.Tight);
            data.secondaryTextures = Array.Empty<SecondarySpriteTexture>();
            return data;
        }

        private static SecondarySpriteTexture CreateSecondarySpriteTexture(string name, SerializedFile assetsFile, long texPathId)
        {
            var sec = (SecondarySpriteTexture)RuntimeHelpers.GetUninitializedObject(typeof(SecondarySpriteTexture));
            sec.name = name;
            sec.texture = new PPtr<Texture2D>(0, texPathId, assetsFile);
            return sec;
        }

        private static SpriteSettings CreateSpriteSettings(uint packed, SpritePackingMode mode, SpritePackingRotation rot, SpriteMeshType meshType)
        {
            var s = (SpriteSettings)RuntimeHelpers.GetUninitializedObject(typeof(SpriteSettings));
            s.packed = packed;
            s.packingMode = mode;
            s.packingRotation = rot;
            s.meshType = meshType;
            return s;
        }

        private static Rectf CreateRectf(float x, float y, float w, float h)
        {
            var r = (Rectf)RuntimeHelpers.GetUninitializedObject(typeof(Rectf));
            r.x = x;
            r.y = y;
            r.width = w;
            r.height = h;
            return r;
        }

        private static byte[] CreateSolidRgba(int w, int h, byte r, byte g, byte b, byte a)
        {
            var data = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                data[i * 4] = r;
                data[i * 4 + 1] = g;
                data[i * 4 + 2] = b;
                data[i * 4 + 3] = a;
            }
            return data;
        }

        private static byte[] CreateTinyPngBytes(byte r, byte g, byte b, byte a)
        {
            using var bmp = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            bmp.Erase(new SKColor(r, g, b, a));
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), "AssetStudio_AdvBatch_" + prefix + "_" + Guid.NewGuid().ToString("N"));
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

        private static string LocateRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Unable to locate repository root.");
        }
    }
}
