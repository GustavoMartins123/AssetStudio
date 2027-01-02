#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.BatchExport;
using AssetStudio.CLI;
using Xunit;

namespace AssetStudio.Tests
{
    [Collection("ResourceReaderXorHeuristic")]
    public sealed class BatchExportAndPresetTests
    {
        private static string CreateTempDir(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), "AssetStudio_BatchExport_" + prefix + "_" + Guid.NewGuid().ToString("N"));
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

        private static AssetsManager LoadFixture(string relativeFixturePath, bool lazyLoading = false)
        {
            string fixturePath = UnityFixtureCorpus.File(relativeFixturePath);
            Assert.True(File.Exists(fixturePath), $"Missing Unity fixture: {fixturePath}");

            var manager = new AssetsManager
            {
                LazyLoading = lazyLoading,
                ReportInputFailures = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false
            };
            manager.LoadFiles(fixturePath);
            return manager;
        }

        [Fact]
        public void Preset_JsonRoundTrip_SchemaValidation_AndOptionsFingerprint()
        {
            var preset = ExportPreset.CreateByContainer();
            preset.Name = "ci-textures-webp";
            preset.Description = "Deterministic WebP texture preset";
            preset.Format.ImageFormat = ImageFormat.Webp;
            preset.Format.WebpQuality = 85;
            preset.Format.WebpLossless = true;
            preset.PathLayout.CollisionPolicy = ExportCollisionPolicy.PathIdSuffix;
            preset.PathLayout.IncludePathIdInName = true;
            preset.Filter.IncludeTypes.Add(ClassIDType.Texture2D);
            preset.Filter.NamePatterns.Add(new ExportStringMatcher { Pattern = "pattern*", MatchKind = ExportMatchKind.Glob });
            preset.Filter.PropertyPredicates.Add(new ExportPropertyPredicate
            {
                PropertyPath = "m_Width",
                Operator = PropertyPredicateOperator.GreaterThanOrEqual,
                Value = "32"
            });
            preset.Filter.Dependencies = new ExportDependencyFilterSpec
            {
                Direction = DependencySelectionDirection.Forward,
                Transitive = true,
                MaxDepth = 8
            };

            string tempDir = CreateTempDir("preset");
            try
            {
                string presetFile = Path.Combine(tempDir, "preset.json");
                preset.SaveToFile(presetFile);

                var loaded = ExportPreset.LoadFromFile(presetFile);
                Assert.Equal(ExportPreset.CurrentSchemaVersion, loaded.SchemaVersion);
                Assert.Equal("ci-textures-webp", loaded.Name);
                Assert.Equal(ImageFormat.Webp, loaded.Format.ImageFormat);
                Assert.True(loaded.Format.WebpLossless);
                Assert.Equal(85, loaded.Format.WebpQuality);
                Assert.Equal(ExportDirectoryLayout.ByContainer, loaded.PathLayout.Layout);
                Assert.Equal(ExportCollisionPolicy.PathIdSuffix, loaded.PathLayout.CollisionPolicy);
                Assert.True(loaded.PathLayout.IncludePathIdInName);
                Assert.Single(loaded.Filter.IncludeTypes);
                Assert.Equal(ClassIDType.Texture2D, loaded.Filter.IncludeTypes[0]);
                Assert.Single(loaded.Filter.NamePatterns);
                Assert.Equal(ExportMatchKind.Glob, loaded.Filter.NamePatterns[0].MatchKind);
                Assert.Single(loaded.Filter.PropertyPredicates);
                Assert.Equal(preset.ComputeOptionsFingerprint(), loaded.ComputeOptionsFingerprint());

                // Changing format must change the options fingerprint
                loaded.Format.ImageFormat = ImageFormat.Png;
                Assert.NotEqual(preset.ComputeOptionsFingerprint(), loaded.ComputeOptionsFingerprint());

                // Unsupported schema version must fail validation
                string badSchemaJson = preset.ToJson().Replace($"\"schemaVersion\": {ExportPreset.CurrentSchemaVersion}", "\"schemaVersion\": 999", StringComparison.Ordinal);
                Assert.Throws<InvalidDataException>(() => ExportPreset.FromJson(badSchemaJson));

                // Invalid regex in filter must fail validation
                var invalidRegexPreset = ExportPreset.CreateDefault();
                invalidRegexPreset.Filter.NamePatterns.Add(new ExportStringMatcher { Pattern = "[unclosed", MatchKind = ExportMatchKind.Regex });
                Assert.NotEmpty(invalidRegexPreset.Validate());
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void PathResolver_Layouts_ReservedDeviceNames_TraversalAndCaseInsensitiveCollisions()
        {
            string tempDir = CreateTempDir("paths");
            try
            {
                var origin1 = AssetHandleOrigin.Intern("CAB-01", "bundle.ab", "hash1", "2022.3.10f1");
                var origin2 = AssetHandleOrigin.Intern("CAB-02", "bundle2.ab", "hash2", "2022.3.10f1");
                var h1 = AssetHandle.CreateWithOrigin(origin1, null, 101, "CON", ClassIDType.Texture2D, "assets/textures/ui/hero.png", 0, 128);
                var h2 = AssetHandle.CreateWithOrigin(origin1, null, 202, "con", ClassIDType.Texture2D, "assets/textures/ui/hero.png", 0, 128);
                var h3 = AssetHandle.CreateWithOrigin(origin2, null, 303, "../../escape:bad*name?", ClassIDType.TextAsset, "assets/data/config.txt", 0, 64);

                // 1. Case-insensitive collision resolution + Windows reserved device name escaping
                var resolverInsensitive = new ExportPathResolver(tempDir, new ExportPathLayoutOptions
                {
                    Layout = ExportDirectoryLayout.ByType,
                    CollisionPolicy = ExportCollisionPolicy.Suffix,
                    CaseSensitivePaths = false
                });

                var r1 = resolverInsensitive.Resolve(h1, h1.Name, ".png");
                var r2 = resolverInsensitive.Resolve(h2, h2.Name, ".png");
                var r3 = resolverInsensitive.Resolve(h3, h3.Name, ".txt");

                Assert.Equal("Texture2D/_CON.png", r1.RelativePosixPath);
                Assert.False(r1.HadCollision);
                Assert.Equal("Texture2D/_con_2.png", r2.RelativePosixPath);
                Assert.True(r2.HadCollision);
                Assert.Equal("Texture2D/_con.png", r2.CollisionOriginalRelativePath);
                Assert.True(SafePathValidator.IsPathWithinRoot(tempDir, r3.FullPath));
                Assert.DoesNotContain("..", r3.RelativePosixPath, StringComparison.Ordinal);

                // 2. Case-sensitive mode preserves distinct casing without collision
                var resolverSensitive = new ExportPathResolver(tempDir, new ExportPathLayoutOptions
                {
                    Layout = ExportDirectoryLayout.ByType,
                    CollisionPolicy = ExportCollisionPolicy.Suffix,
                    CaseSensitivePaths = true
                });

                var s1 = resolverSensitive.Resolve(h1, "Hero", ".png");
                var s2 = resolverSensitive.Resolve(h2, "hero", ".png");
                Assert.Equal("Texture2D/Hero.png", s1.RelativePosixPath);
                Assert.Equal("Texture2D/hero.png", s2.RelativePosixPath);
                Assert.False(s2.HadCollision);

                // 3. ByContainer, BySourceFile, Flat, and Template layouts
                var byContainer = new ExportPathResolver(tempDir, new ExportPathLayoutOptions
                {
                    Layout = ExportDirectoryLayout.ByContainer,
                    CollisionPolicy = ExportCollisionPolicy.PathIdSuffix,
                    CaseSensitivePaths = false
                });
                var c1 = byContainer.Resolve(h1, "Hero", ".png");
                var c2 = byContainer.Resolve(h2, "Hero", ".png");
                Assert.Equal("assets/textures/ui/Hero.png", c1.RelativePosixPath);
                Assert.Equal("assets/textures/ui/Hero_202.png", c2.RelativePosixPath);

                var bySource = new ExportPathResolver(tempDir, new ExportPathLayoutOptions
                {
                    Layout = ExportDirectoryLayout.BySourceFile
                });
                Assert.Equal("CAB-01/Texture2D/Hero.png", bySource.Resolve(h1, "Hero", ".png").RelativePosixPath);

                var byTemplate = new ExportPathResolver(tempDir, new ExportPathLayoutOptions
                {
                    Layout = ExportDirectoryLayout.Template,
                    Template = "{unityVersion}/{sourceFile}/{type}/{name}_{pathId}"
                });
                Assert.Equal("2022.3.10f1/CAB-01/Texture2D/Hero_101.png", byTemplate.Resolve(h1, "Hero", ".png").RelativePosixPath);
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        [Fact]
        public void BatchExport_RealUnity2022_3Fixture_IsDeterministicAcrossTwoIndependentRuns()
        {
            string run1Dir = CreateTempDir("det1");
            string run2Dir = CreateTempDir("det2");
            try
            {
                var preset = ExportPreset.CreateDefault();
                preset.PathLayout.Layout = ExportDirectoryLayout.ByType;
                preset.PathLayout.CollisionPolicy = ExportCollisionPolicy.Suffix;
                preset.Filter.IncludeTypes.AddRange(new[]
                {
                    ClassIDType.Texture2D,
                    ClassIDType.TextAsset,
                    ClassIDType.Mesh,
                    ClassIDType.AudioClip
                });

                BatchExportResult result1;
                using (var mgr1 = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture"))
                {
                    var engine1 = new BatchExportEngine(mgr1, preset);
                    result1 = engine1.Execute(new BatchExportRequest
                    {
                        InputPath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"),
                        OutputDirectory = run1Dir
                    });
                }

                BatchExportResult result2;
                using (var mgr2 = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture"))
                {
                    var engine2 = new BatchExportEngine(mgr2, preset);
                    result2 = engine2.Execute(new BatchExportRequest
                    {
                        InputPath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"),
                        OutputDirectory = run2Dir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, result1.OutcomeStatus);
                Assert.Equal(ExportOutcomeStatus.Completed, result2.OutcomeStatus);
                Assert.True(result1.Manifest.Summary.ExportedCount > 0);
                Assert.Equal(result1.Manifest.Summary.ExportedCount, result2.Manifest.Summary.ExportedCount);
                Assert.Equal(result1.Manifest.Entries.Count, result2.Manifest.Entries.Count);

                for (int i = 0; i < result1.Manifest.Entries.Count; i++)
                {
                    var e1 = result1.Manifest.Entries[i];
                    var e2 = result2.Manifest.Entries[i];
                    Assert.Equal(e1.SourceKey, e2.SourceKey);
                    Assert.Equal(e1.OutputRelativePath, e2.OutputRelativePath);
                    Assert.Equal(e1.Status, e2.Status);
                    Assert.Equal(e1.Sha256, e2.Sha256);
                    Assert.Equal(e1.OutputByteSize, e2.OutputByteSize);
                }
            }
            finally
            {
                TryDeleteDir(run1Dir);
                TryDeleteDir(run2Dir);
            }
        }

        [Fact]
        public void BatchExport_Resume_SkipsValidOutputs_AndReexportsOnlyCorruptedOrDeletedFiles()
        {
            string outDir = CreateTempDir("resume");
            try
            {
                string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                var preset = ExportPreset.CreateDefault();
                preset.Filter.IncludeTypes.AddRange(new[] { ClassIDType.Texture2D, ClassIDType.TextAsset, ClassIDType.Mesh });
                preset.Execution.ResumeEnabled = true;
                preset.Execution.VerifyChecksumsOnResume = true;

                // Run 1: initial export
                BatchExportResult run1;
                using (var mgr = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture"))
                {
                    run1 = new BatchExportEngine(mgr, preset).Execute(new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = outDir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, run1.OutcomeStatus);
                int totalExported = run1.Manifest.Summary.ExportedCount;
                Assert.True(totalExported >= 3, $"Expected at least 3 exported assets, got {totalExported}.");
                Assert.Equal(0, run1.Manifest.Summary.ResumedSkippedCount);

                var exportedEntries = run1.Manifest.Entries.Where(e => e.Status == BatchEntryStatus.Exported).ToList();
                var untouchedEntry = exportedEntries[0];
                string untouchedFullPath = Path.Combine(outDir, untouchedEntry.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                var originalTimestamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(untouchedFullPath, originalTimestamp);

                // Run 2: full resume should skip ALL valid files without rewriting or duplicating
                BatchExportResult run2;
                using (var mgr = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture"))
                {
                    run2 = new BatchExportEngine(mgr, preset).Execute(new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = outDir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, run2.OutcomeStatus);
                Assert.Equal(0, run2.Manifest.Summary.ExportedCount);
                Assert.Equal(totalExported, run2.Manifest.Summary.ResumedSkippedCount);
                Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(untouchedFullPath));

                // Corrupt one file and delete another; Run 3 should re-export ONLY those 2 files
                var corruptedEntry = exportedEntries[1];
                var deletedEntry = exportedEntries[2];
                string corruptedPath = Path.Combine(outDir, corruptedEntry.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));
                string deletedPath = Path.Combine(outDir, deletedEntry.OutputRelativePath.Replace('/', Path.DirectorySeparatorChar));

                File.WriteAllText(corruptedPath, "corrupted-payload");
                File.Delete(deletedPath);

                BatchExportResult run3;
                using (var mgr = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture"))
                {
                    run3 = new BatchExportEngine(mgr, preset).Execute(new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = outDir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, run3.OutcomeStatus);
                Assert.Equal(2, run3.Manifest.Summary.ExportedCount);
                Assert.Equal(totalExported - 2, run3.Manifest.Summary.ResumedSkippedCount);
                Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(untouchedFullPath));
                Assert.Equal(corruptedEntry.Sha256, BatchExportManifest.ComputeFileSha256(corruptedPath));
                Assert.Equal(deletedEntry.Sha256, BatchExportManifest.ComputeFileSha256(deletedPath));

                // Changing preset format options invalidates fingerprint and re-exports all
                var changedPreset = preset.Clone();
                changedPreset.Format.ImageFormat = ImageFormat.Webp;
                BatchExportResult run4;
                using (var mgr = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture"))
                {
                    run4 = new BatchExportEngine(mgr, changedPreset).Execute(new BatchExportRequest
                    {
                        InputPath = fixturePath,
                        OutputDirectory = outDir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, run4.OutcomeStatus);
                Assert.Equal(totalExported, run4.Manifest.Summary.ExportedCount);
                Assert.Equal(0, run4.Manifest.Summary.ResumedSkippedCount);
            }
            finally
            {
                TryDeleteDir(outDir);
            }
        }

        [Fact]
        public void BatchExport_ComposableFilters_PropertyPredicates_AndDependencyGraphSelection()
        {
            string outDir = CreateTempDir("filters");
            try
            {
                string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                using var mgr = LoadFixture("2022.3/fixture/StandaloneWindows64/lz4/fixture", lazyLoading: false);

                // 1. Serialized property predicate filter: Texture2D with m_Width >= 64
                var propFilter = new ExportFilterSpec
                {
                    IncludeTypes = new List<ClassIDType> { ClassIDType.Texture2D },
                    PropertyPredicates = new List<ExportPropertyPredicate>
                    {
                        new()
                        {
                            PropertyPath = "m_Width",
                            Operator = PropertyPredicateOperator.GreaterThanOrEqual,
                            Value = "64"
                        }
                    }
                };

                var matchedLargeTextures = ExportFilterEvaluator.SelectHandles(mgr, propFilter);
                Assert.NotEmpty(matchedLargeTextures);
                foreach (var handle in matchedLargeTextures)
                {
                    var tex = Assert.IsType<Texture2D>(handle.RealObject ?? mgr.ResolveHandle(handle));
                    Assert.True(tex.m_Width >= 64, $"Expected width >= 64, got {tex.m_Width} for {tex.m_Name}");
                }

                // 2. Dependency filter using AssetDependencyGraph: pick a Material seed and pull its forward dependencies
                var graph = AssetDependencyGraph.Build(mgr.assetsFileList);
                var depResolver = new AssetDependencyGraphBatchResolver(graph);

                var materialHandles = ExportFilterEvaluator.GetAllHandles(mgr).Where(h => h.Type == ClassIDType.Material).ToList();
                Assert.NotEmpty(materialHandles);

                var depFilter = new ExportFilterSpec
                {
                    IncludeTypes = new List<ClassIDType> { ClassIDType.Material },
                    Dependencies = new ExportDependencyFilterSpec
                    {
                        Direction = DependencySelectionDirection.Forward,
                        Transitive = true,
                        IncludeSeeds = true
                    }
                };

                var depSelection = ExportFilterEvaluator.SelectHandles(mgr, depFilter, depResolver);
                Assert.True(depSelection.Count > materialHandles.Count, "Forward dependency expansion should pull referenced assets beyond the Material seeds.");
                Assert.Contains(depSelection, h => h.Type == ClassIDType.Material);
                Assert.Contains(depSelection, h => h.Type != ClassIDType.Material);
            }
            finally
            {
                TryDeleteDir(outDir);
            }
        }

        [Fact]
        public void BatchExport_RecordsExplicitFormatLimitationLosses_ForHdrAndJpegAlpha()
        {
            string outDir = CreateTempDir("losses");
            try
            {
                string hdrFixture = UnityFixtureCorpus.File("2022.3/StandaloneWindows64/hdr-terrain");
                var preset = ExportPreset.CreateDefault();
                preset.Format.ImageFormat = ImageFormat.Jpeg;
                preset.Filter.IncludeTypes.Add(ClassIDType.Texture2D);

                BatchExportResult result;
                using (var mgr = LoadFixture("2022.3/StandaloneWindows64/hdr-terrain"))
                {
                    result = new BatchExportEngine(mgr, preset).Execute(new BatchExportRequest
                    {
                        InputPath = hdrFixture,
                        OutputDirectory = outDir
                    });
                }

                Assert.Equal(ExportOutcomeStatus.Completed, result.OutcomeStatus);
                Assert.True(result.Manifest.Summary.ExportedCount > 0);
                Assert.True(result.Manifest.Summary.FormatLossCount > 0);
                Assert.Contains(
                    result.Manifest.Entries.SelectMany(e => e.FormatLosses),
                    loss => loss.Code == "HdrClampedToLdr" || loss.Code == "AlphaChannelDiscarded" || loss.Code == "LossyImageCompression");
            }
            finally
            {
                TryDeleteDir(outDir);
            }
        }

        [Fact]
        public void Cli_BatchExport_PresetResumeDepsAndJsonOutput_WorksWithoutBreakingLegacyExport()
        {
            string tempDir = CreateTempDir("cli");
            try
            {
                string fixturePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
                string presetPath = Path.Combine(tempDir, "saved-preset.json");
                string batchOutDir = Path.Combine(tempDir, "batch-out");
                string legacyOutDir = Path.Combine(tempDir, "legacy-out");

                // 1. Run batch-export with --save-preset and --format json
                using (var stdout1 = new StringWriter())
                using (var stderr1 = new StringWriter())
                {
                    int code1 = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--output", batchOutDir,
                        "--type", "Texture2D,TextAsset",
                        "--layout", "by-type",
                        "--save-preset", presetPath,
                        "--format", "json"
                    }, stdout1, stderr1);

                    Assert.Equal(CliRunner.ExitSuccess, code1);
                    Assert.True(File.Exists(presetPath));

                    using var doc = JsonDocument.Parse(stdout1.ToString());
                    var root = doc.RootElement;
                    Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                    Assert.Equal("Completed", root.GetProperty("outcomeStatus").GetString());
                    Assert.True(root.GetProperty("summary").GetProperty("exportedCount").GetInt32() > 0);
                    Assert.Equal(0, root.GetProperty("summary").GetProperty("resumedSkippedCount").GetInt32());
                }

                // 2. Resume using saved --preset and --resume: all outputs should be resumed-skipped
                using (var stdout2 = new StringWriter())
                using (var stderr2 = new StringWriter())
                {
                    int code2 = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--output", batchOutDir,
                        "--preset", presetPath,
                        "--resume",
                        "--format", "json"
                    }, stdout2, stderr2);

                    Assert.Equal(CliRunner.ExitSuccess, code2);

                    using var doc = JsonDocument.Parse(stdout2.ToString());
                    var summary = doc.RootElement.GetProperty("summary");
                    Assert.Equal(0, summary.GetProperty("exportedCount").GetInt32());
                    Assert.True(summary.GetProperty("resumedSkippedCount").GetInt32() > 0);
                }

                // 3. CLI --deps forward test
                string depsOutDir = Path.Combine(tempDir, "deps-out");
                using (var stdoutDeps = new StringWriter())
                using (var stderrDeps = new StringWriter())
                {
                    int codeDeps = CliRunner.Run(new[]
                    {
                        "batch-export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--output", depsOutDir,
                        "--type", "Material",
                        "--deps", "forward",
                        "--dry-run",
                        "--format", "json"
                    }, stdoutDeps, stderrDeps);

                    Assert.Equal(CliRunner.ExitSuccess, codeDeps);
                    using var doc = JsonDocument.Parse(stdoutDeps.ToString());
                    Assert.True(doc.RootElement.GetProperty("summary").GetProperty("plannedCount").GetInt32() > 1);
                }

                // 4. Verify legacy `export` command still works unchanged
                using (var stdout3 = new StringWriter())
                using (var stderr3 = new StringWriter())
                {
                    int code3 = CliRunner.Run(new[]
                    {
                        "export",
                        "--no-local-profiles",
                        "--no-decompression-cache",
                        fixturePath,
                        "--output", legacyOutDir,
                        "--type", "TextAsset",
                        "--format", "json"
                    }, stdout3, stderr3);

                    Assert.Equal(CliRunner.ExitSuccess, code3);
                    using var doc = JsonDocument.Parse(stdout3.ToString());
                    Assert.Equal("CliExport", doc.RootElement.GetProperty("operation").GetString());
                    Assert.True(doc.RootElement.GetProperty("exportedCount").GetInt32() > 0);
                }
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }
    }
}
