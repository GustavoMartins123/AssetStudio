#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Live2D;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public sealed class LargeScaleBenchmarkTests
    {
        private const long MiB = 1024L * 1024L;
        private const long GiB = 1024L * 1024L * 1024L;
        private const long TiB = 1024L * GiB;
        private const long MaxSparsePhysicalBytes = 16L * MiB;

        private readonly ITestOutputHelper _output;

        public LargeScaleBenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void AssetCountTiers_AllTenPresetsDefinedDeterministicAndScaledExecutionVerifiesIntegrity()
        {
            long[] expectedTiers =
            {
                1_000L, 10_000L, 50_000L, 100_000L, 250_000L,
                500_000L, 1_000_000L, 2_000_000L, 5_000_000L, 10_000_000L
            };
            Assert.Equal(expectedTiers, AssetCountPresets.StandardAssetCounts.ToArray());

            const ulong seed = 0xCAFE_BABE_1234_5678UL;
            var detOptions = new LargeScaleDatasetOptions
            {
                AssetCount = (long)AssetCountPreset.Count1K,
                Layout = PhysicalLayoutScenario.FewFilesManyObjects,
                ExecutionKind = BenchmarkExecutionKind.MaterializedThroughput,
                Seed = seed,
                FileCountHint = 2
            };

            using (var wsA = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-det-a"))
            using (var wsB = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-det-b"))
            {
                var manifestA = LargeScaleSyntheticDatasetGenerator.Generate(wsA, detOptions);
                var manifestB = LargeScaleSyntheticDatasetGenerator.Generate(wsB, detOptions);
                Assert.Equal(detOptions.AssetCount, manifestA.AssetCount);
                Assert.Equal(manifestA.ContentDigestSha256, manifestB.ContentDigestSha256);
            }

            var distribution = AssetTypeDistributionProfile.CreateBalancedDefault();
            long[] runnableTiers = { 1_000L, 10_000L, 50_000L, 100_000L, 250_000L };
            foreach (long tier in runnableTiers)
            {
                var sw = Stopwatch.StartNew();
                var index = new ProjectIndex();
                long inserted = LargeScaleSyntheticDatasetGenerator.PopulateProceduralIndexStreaming(
                    index,
                    tier,
                    seed,
                    distribution);
                sw.Stop();

                Assert.Equal(tier, inserted);
                Assert.Equal(tier, index.Count);
                _output.WriteLine($"Procedural index {AssetCountPresets.FormatCount(tier)}: {sw.Elapsed.TotalMilliseconds:0.0} ms");
                index.Clear();
            }

            using var capWs = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-1m-cap");
            var oneMillionReq = new CapacityRequirement(
                RequiredPhysicalDiskBytes: 0L,
                RequiredLogicalDiskBytes: 0L,
                RequiredRamBytes: 1_000_000L * 320L,
                RequiresSparseFiles: false,
                Requires64BitProcess: true);
            var check = HostCapacityVerifier.Check(capWs.Root, oneMillionReq, maxDiskFraction: 0.70, maxRamFraction: 0.55);
            if (check.CanExecute)
            {
                var sw = Stopwatch.StartNew();
                var index = new ProjectIndex();
                long inserted = LargeScaleSyntheticDatasetGenerator.PopulateProceduralIndexStreaming(
                    index,
                    1_000_000L,
                    seed,
                    distribution);
                sw.Stop();

                Assert.Equal(1_000_000L, inserted);
                Assert.Equal(1_000_000, index.Count);
                _output.WriteLine($"Procedural index 1M: {sw.Elapsed.TotalMilliseconds:0.0} ms");
                index.Clear();
            }
            else
            {
                Assert.False(string.IsNullOrWhiteSpace(check.UnavailableReason));
                _output.WriteLine($"Procedural index 1M guarded by capacity check: {check.UnavailableReason}");
            }
        }

        [Fact]
        public void PhysicalLayouts_AllThirteenScenariosLoadAndVerifyIntegrity()
        {
            var allLayouts = Enum.GetValues<PhysicalLayoutScenario>();
            Assert.Equal(13, allLayouts.Length);

            foreach (var layout in allLayouts)
            {
                string capturedRoot;
                var sw = Stopwatch.StartNew();
                using (var ws = new ScopedBenchmarkWorkspace(prefix: $"assetstudio-ls-{layout.ToString().ToLowerInvariant()}"))
                {
                    capturedRoot = ws.Root;
                    bool sparse = layout is PhysicalLayoutScenario.GiantIndividualBundles or PhysicalLayoutScenario.ResSAndResourceFiles;
                    if (sparse)
                    {
                        var sparseProbe = SparseFileSupport.ProbeSparseFileSupport(ws.Root);
                        sparse = sparseProbe.Supported;
                    }

                    long logicalSize = layout switch
                    {
                        PhysicalLayoutScenario.GiantIndividualBundles => sparse ? 1L * GiB : 2L * MiB,
                        PhysicalLayoutScenario.ResSAndResourceFiles => sparse ? 1L * GiB : 256L * 1024L,
                        _ => 256L * 1024L
                    };

                    int fileHint = layout switch
                    {
                        PhysicalLayoutScenario.ThousandsOfSmallBundles => 1_000,
                        PhysicalLayoutScenario.ManyFilesFewObjects => 20,
                        PhysicalLayoutScenario.RepeatedFileNames => 6,
                        PhysicalLayoutScenario.DuplicateCabs => 4,
                        PhysicalLayoutScenario.SharedExternalFiles => 4,
                        PhysicalLayoutScenario.GiantIndividualBundles => 1,
                        _ => 2
                    };

                    long assetCount = layout switch
                    {
                        PhysicalLayoutScenario.ThousandsOfSmallBundles => 1_000L,
                        PhysicalLayoutScenario.DeeplyNestedDirectories => 32L,
                        PhysicalLayoutScenario.RepeatedContainers => 16L,
                        _ => 64L
                    };

                    var options = new LargeScaleDatasetOptions
                    {
                        AssetCount = assetCount,
                        Layout = layout,
                        LogicalSizeBytes = logicalSize,
                        ExecutionKind = sparse ? BenchmarkExecutionKind.SparseFiles : BenchmarkExecutionKind.MaterializedThroughput,
                        Seed = 0x1020_3040_5060_7080UL,
                        FileCountHint = fileHint,
                        NestingDepth = 16,
                        SplitPartCount = 4,
                        UseSparseFiles = sparse,
                        BundleCompression = layout == PhysicalLayoutScenario.GiantIndividualBundles && sparse
                            ? UnityFsCompressionMode.None
                            : UnityFsCompressionMode.Lz4
                    };

                    var manifest = LargeScaleSyntheticDatasetGenerator.Generate(ws, options);
                    Assert.True(manifest.FileCount > 0, $"Layout {layout} generated no files.");

                    using var manager = new AssetsManager
                    {
                        InstanceDisableMemoryPressureCheck = true,
                        AutoLoadExternalDependencies = layout == PhysicalLayoutScenario.SharedExternalFiles,
                        LazyLoading = layout == PhysicalLayoutScenario.GiantIndividualBundles && sparse
                    };
                    manager.LoadFolder(manifest.RootDirectory);

                    long loadedObjects = manager.assetsFileList.Sum(static f => (long)f.m_Objects.Count);
                    Assert.True(manager.assetsFileList.Count > 0, $"Layout {layout} loaded zero serialized files.");
                    Assert.True(loadedObjects > 0, $"Layout {layout} loaded zero objects.");

                    switch (layout)
                    {
                        case PhysicalLayoutScenario.FewFilesManyObjects:
                            Assert.True(manifest.FileCount <= 4, $"Expected <= 4 files for FewFilesManyObjects, got {manifest.FileCount}.");
                            Assert.True(manager.assetsFileList.Count <= 4, $"Expected <= 4 loaded files for FewFilesManyObjects, got {manager.assetsFileList.Count}.");
                            Assert.True(loadedObjects >= assetCount, $"Expected >= {assetCount} objects for FewFilesManyObjects, got {loadedObjects}.");
                            break;
                        case PhysicalLayoutScenario.ManyFilesFewObjects:
                            Assert.True(manifest.FileCount >= 20, $"Expected >= 20 files for ManyFilesFewObjects, got {manifest.FileCount}.");
                            Assert.Equal(manifest.FileCount, manager.assetsFileList.Count);
                            Assert.True(loadedObjects >= assetCount, $"Expected >= {assetCount} objects for ManyFilesFewObjects, got {loadedObjects}.");
                            break;
                        case PhysicalLayoutScenario.ThousandsOfSmallBundles:
                            Assert.Equal(1_000, manifest.BundlePaths.Count);
                            Assert.Equal(1_000, manager.assetsFileList.Count);
                            break;
                        case PhysicalLayoutScenario.GiantIndividualBundles:
                            Assert.True(manifest.BundlePaths.Count >= 1);
                            string giantBundlePath = Assert.Single(manifest.BundlePaths);
                            if (sparse)
                            {
                                Assert.Equal(logicalSize, new FileInfo(giantBundlePath).Length);
                                Assert.True(SparseFileSupport.TryGetPhysicalAllocatedBytes(giantBundlePath, out long physicalGiantBytes));
                                Assert.True(physicalGiantBytes < MaxSparsePhysicalBytes, $"Expected sparse giant bundle physical bytes < 16 MiB, got {physicalGiantBytes:N0}.");
                                Assert.NotEmpty(manifest.SparseBundleProbes);
                                VerifySparseBundleProbes(ws.Root, giantBundlePath, manifest, (int)assetCount);
                            }
                            break;
                        case PhysicalLayoutScenario.DeeplyNestedDirectories:
                            Assert.NotNull(manifest.PrimaryAssetsPath);
                            string primaryDir = Path.GetDirectoryName(manifest.PrimaryAssetsPath!)!;
                            string relFromWorkspace = Path.GetRelativePath(ws.Root, primaryDir);
                            string relFromDataset = Path.GetRelativePath(manifest.RootDirectory, primaryDir);
                            int wsDepth = relFromWorkspace.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries).Length;
                            int dsDepth = relFromDataset.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries).Length;
                            Assert.True(wsDepth >= 16, $"Expected directory depth >= 16 beneath workspace root, got {wsDepth} ({relFromWorkspace}).");
                            Assert.True(dsDepth >= 16, $"Expected directory depth >= 16 beneath dataset root, got {dsDepth} ({relFromDataset}).");
                            Assert.Equal(dsDepth, manifest.NestedArchiveDepth);
                            Assert.True(loadedObjects >= 32);
                            break;
                        case PhysicalLayoutScenario.RepeatedFileNames:
                            Assert.Equal(6, manager.assetsFileList.Count);
                            Assert.All(manager.assetsFileList, f => Assert.Equal(LargeScaleSyntheticDatasetGenerator.DefaultRepeatedFileName, f.fileName));
                            break;
                        case PhysicalLayoutScenario.RepeatedContainers:
                            var bundleObj = manager.assetsFileList.SelectMany(static f => f.Objects).OfType<AssetBundle>().FirstOrDefault();
                            Assert.NotNull(bundleObj);
                            int matchedContainers = bundleObj!.m_Container.Count(kv =>
                                string.Equals(kv.Key, LargeScaleSyntheticDatasetGenerator.DefaultRepeatedContainerPath, StringComparison.OrdinalIgnoreCase));
                            Assert.True(matchedContainers > 1, $"Expected multiple entries for repeated container path, found {matchedContainers}.");
                            break;
                        case PhysicalLayoutScenario.DuplicateCabs:
                            Assert.Equal(4, manifest.BundlePaths.Count);
                            Assert.Single(manager.assetsFileList);
                            break;
                        case PhysicalLayoutScenario.MultiFolderDistributed:
                            var distinctFolders = new HashSet<string>(
                                manifest.GeneratedFiles.Select(static p => Path.GetDirectoryName(p)!),
                                StringComparer.OrdinalIgnoreCase);
                            Assert.True(distinctFolders.Count >= 4, $"Expected >= 4 distinct folders for MultiFolderDistributed, got {distinctFolders.Count}.");
                            break;
                        case PhysicalLayoutScenario.SharedExternalFiles:
                            Assert.Contains(manager.assetsFileList, f => string.Equals(f.fileName, LargeScaleSyntheticDatasetGenerator.DefaultExternalBaseFileName, StringComparison.OrdinalIgnoreCase));
                            Assert.True(manager.assetsFileList.Count >= 4);
                            break;
                        case PhysicalLayoutScenario.ResSAndResourceFiles:
                            VerifyLoadedResourceProbes(manager, manifest);
                            break;
                        case PhysicalLayoutScenario.SplitNFiles:
                            Assert.Equal(4, manifest.SplitPartPaths.Count);
                            Assert.Single(manager.assetsFileList);
                            Assert.Equal(64L, loadedObjects);
                            break;
                        case PhysicalLayoutScenario.NestedArchives:
                            Assert.Equal(3, manifest.NestedArchiveDepth);
                            Assert.Single(manager.assetsFileList);
                            Assert.Equal(64L, loadedObjects);
                            break;
                    }
                }

                sw.Stop();
                Assert.False(Directory.Exists(capturedRoot), $"Workspace directory leaked for layout {layout}.");
                _output.WriteLine($"Layout {layout}: {sw.Elapsed.TotalMilliseconds:0.0} ms");
            }
        }

        [Fact]
        public void LogicalSizeTiers_AddressingSparseUpToOneTerabyteAndMaterializedThroughputDifferentiated()
        {
            Assert.Equal(10, LogicalSizePresets.StandardPresets.Count);
            Assert.Equal(100L * MiB, LogicalSizePreset.Size100MB.ToBytes());
            Assert.Equal(TiB, LogicalSizePreset.Size1TB.ToBytes());

            using var ws = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-sizes");
            var sparseSupport = SparseFileSupport.ProbeSparseFileSupport(ws.Root);
            _output.WriteLine($"Sparse support: {sparseSupport.Supported} on {sparseSupport.FileSystemDetails} (probe physical={sparseSupport.PhysicalAllocatedBytes:N0} B)");

            Assert.True(sparseSupport.Supported, $"Expected sparse file support on workspace drive: {sparseSupport.Reason}");

            foreach (var tier in LogicalSizePresets.StandardPresets)
            {
                long targetBytes = tier.ToBytes();
                var sw = Stopwatch.StartNew();
                using var tierWs = new ScopedBenchmarkWorkspace(prefix: $"assetstudio-ls-sp-{tier.ToString().ToLowerInvariant()}");
                var options = new LargeScaleDatasetOptions
                {
                    AssetCount = 16,
                    Layout = PhysicalLayoutScenario.ResSAndResourceFiles,
                    LogicalSizeBytes = targetBytes,
                    ExecutionKind = BenchmarkExecutionKind.SparseFiles,
                    Seed = 0x51A7_E5ED_0001_2026UL,
                    UseSparseFiles = true
                };

                var manifest = LargeScaleSyntheticDatasetGenerator.Generate(tierWs, options);
                var resSProbe = manifest.ResourceProbes.First(static p => p.AssetKind == SyntheticAssetKind.Texture2D);
                long physicalResSBytes = VerifySparseResourceFileAndProbes(resSProbe.AbsoluteFilePath, targetBytes, manifest.ResourceProbes, tier);

                var resourceProbe = manifest.ResourceProbes.First(static p => p.AssetKind == SyntheticAssetKind.AudioClip);
                Assert.Contains(".resource", resourceProbe.RelativeFilePath, StringComparison.OrdinalIgnoreCase);
                long physicalResourceBytes = VerifySparseResourceFileAndProbes(resourceProbe.AbsoluteFilePath, targetBytes, manifest.ResourceProbes, tier);

                sw.Stop();
                _output.WriteLine($"Sparse .resS/.resource {LogicalSizePresets.FormatLogicalSize(targetBytes)}: length={targetBytes:N0}, resSPhysical={physicalResSBytes:N0} B, resourcePhysical={physicalResourceBytes:N0} B, probes={manifest.ResourceProbes.Count}, elapsed={sw.Elapsed.TotalMilliseconds:0.0} ms");
            }

            LogicalSizePreset[] sparseBundleTiers = { LogicalSizePreset.Size10GB, LogicalSizePreset.Size1TB };
            foreach (var tier in sparseBundleTiers)
            {
                long targetBytes = tier.ToBytes();
                var sw = Stopwatch.StartNew();
                using var bundleWs = new ScopedBenchmarkWorkspace(prefix: $"assetstudio-ls-b-{tier.ToString().ToLowerInvariant()}");
                var bundleOptions = new LargeScaleDatasetOptions
                {
                    AssetCount = 12,
                    Layout = PhysicalLayoutScenario.GiantIndividualBundles,
                    LogicalSizeBytes = targetBytes,
                    ExecutionKind = BenchmarkExecutionKind.SparseFiles,
                    Seed = 0xBEEF_CAFE_0001_0002UL,
                    FileCountHint = 1,
                    UseSparseFiles = true,
                    BundleCompression = UnityFsCompressionMode.None
                };

                var manifest = LargeScaleSyntheticDatasetGenerator.Generate(bundleWs, bundleOptions);
                string bundlePath = Assert.Single(manifest.BundlePaths);
                long actualBundleLength = new FileInfo(bundlePath).Length;
                Assert.Equal(targetBytes, actualBundleLength);
                Assert.True(SparseFileSupport.TryGetPhysicalAllocatedBytes(bundlePath, out long physicalBundleBytes));
                Assert.True(physicalBundleBytes < MaxSparsePhysicalBytes, $"Expected sparse UnityFS physical bytes < 16 MiB for {tier}, got {physicalBundleBytes:N0}.");
                VerifySparseBundleProbes(bundleWs.Root, bundlePath, manifest, expectedObjectCount: 12);

                sw.Stop();
                _output.WriteLine($"Sparse UnityFS {LogicalSizePresets.FormatLogicalSize(targetBytes)}: length={actualBundleLength:N0}, physical={physicalBundleBytes:N0} B, probes={manifest.SparseBundleProbes.Count}, elapsed={sw.Elapsed.TotalMilliseconds:0.0} ms");
            }

            long materializedSize = 100L * MiB;
            using (var matWs = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-mat100mb"))
            {
                var matReq = new CapacityRequirement(
                    RequiredPhysicalDiskBytes: 300L * MiB,
                    RequiredLogicalDiskBytes: 200L * MiB,
                    RequiredRamBytes: 128L * MiB,
                    RequiresSparseFiles: false,
                    Requires64BitProcess: false);
                var check = HostCapacityVerifier.Check(matWs.Root, matReq);
                Assert.True(check.CanExecute, check.UnavailableReason);

                var writeSw = Stopwatch.StartNew();
                var matManifest = LargeScaleSyntheticDatasetGenerator.Generate(
                    matWs,
                    new LargeScaleDatasetOptions
                    {
                        AssetCount = 12,
                        Layout = PhysicalLayoutScenario.ResSAndResourceFiles,
                        LogicalSizeBytes = materializedSize,
                        ExecutionKind = BenchmarkExecutionKind.MaterializedThroughput,
                        Seed = 0xAA55_1234_5678_9AB0UL,
                        UseSparseFiles = false
                    });
                writeSw.Stop();

                Assert.True(matManifest.PhysicalDiskBytes >= materializedSize * 2L);
                double writeMbps = (matManifest.PhysicalDiskBytes / (double)MiB) / Math.Max(0.001, writeSw.Elapsed.TotalSeconds);

                var readSw = Stopwatch.StartNew();
                byte[] buffer = new byte[1024 * 1024];
                long totalRead = 0L;
                foreach (string file in matManifest.GeneratedFiles)
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buffer.Length, FileOptions.SequentialScan);
                    int r;
                    while ((r = fs.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalRead += r;
                    }
                }
                readSw.Stop();
                double readMbps = (totalRead / (double)MiB) / Math.Max(0.001, readSw.Elapsed.TotalSeconds);

                var resProbe = matManifest.ResourceProbes.First();
                using (var fs = new FileStream(resProbe.AbsoluteFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs))
                using (var session = new ResourceReader(br, resProbe.Offset, resProbe.Length).OpenReadSession())
                {
                    byte[] probeBuf = new byte[resProbe.Length];
                    Assert.Equal(resProbe.Length, session.ReadSegment(0L, probeBuf, 0, resProbe.Length));
                    Assert.Equal(resProbe.ExpectedSha256Hex, LargeScaleSyntheticDatasetGenerator.ComputeSha256Hex(probeBuf));
                }

                _output.WriteLine($"MaterializedThroughput 100 MiB x2: physical={matManifest.PhysicalDiskBytes:N0} B, write={writeMbps:0.0} MiB/s, read={readMbps:0.0} MiB/s");
            }
        }

        [Fact]
        public void AllTwentyThreeUnityAssetTypes_GeneratedParsedAndLive2DDetected()
        {
            using var ws = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-all23");
            string assetsPath = ws.GetPath("all23_types.assets");
            string live2dOutDir = ws.CreateSubdirectory("live2d-out");

            const int setsCount = 2;
            LargeScaleSyntheticDatasetGenerator.WriteAllTwentyThreeAssetTypesFile(
                assetsPath,
                setsCount,
                seed: 0x2323_2323_0000_0001UL,
                includeAssetBundleManifest: true);

            using var manager = new AssetsManager { InstanceDisableMemoryPressureCheck = true };
            manager.LoadFiles(assetsPath);
            Assert.Single(manager.assetsFileList);

            var allObjects = manager.assetsFileList[0].Objects;
            var presentClassIds = new HashSet<ClassIDType>(allObjects.Select(static o => o.type));

            foreach (var kind in SyntheticAssetKinds.All)
            {
                ClassIDType expectedClassId = kind.ToClassIdType();
                Assert.True(presentClassIds.Contains(expectedClassId), $"Missing generated ClassIDType.{expectedClassId} for {kind}.");
            }

            var monoBehaviours = allObjects.OfType<MonoBehaviour>().ToList();
            Assert.True(monoBehaviours.Count >= setsCount * 2);
            Assert.True(monoBehaviours.Count(static mb => !mb.m_GameObject.IsNull) >= setsCount);
            Assert.True(monoBehaviours.Count(static mb => mb.m_GameObject.IsNull) >= setsCount);

            Assert.True(allObjects.OfType<Texture2D>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Texture2DArray>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Cubemap>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Sprite>().Count() >= setsCount);
            Assert.True(allObjects.OfType<SpriteAtlas>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Mesh>().Count() >= setsCount);
            Assert.True(allObjects.OfType<SkinnedMeshRenderer>().Count() >= setsCount);
            Assert.True(allObjects.OfType<GameObject>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Transform>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Material>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Shader>().Count() >= setsCount);
            Assert.True(allObjects.OfType<ComputeShader>().Count() >= setsCount);
            Assert.True(allObjects.OfType<AnimationClip>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Animator>().Count() >= setsCount);
            Assert.True(allObjects.OfType<AudioClip>().Count() >= setsCount);
            Assert.True(allObjects.OfType<VideoClip>().Count() >= setsCount);
            Assert.True(allObjects.OfType<TextAsset>().Count() >= setsCount * 2);
            Assert.True(allObjects.OfType<TerrainData>().Count() >= setsCount);
            Assert.True(allObjects.OfType<Font>().Count() >= setsCount);
            Assert.True(allObjects.Count(static o => o.type == ClassIDType.ParticleSystem && o.GetType() == typeof(Object)) >= setsCount);

            Assert.All(allObjects.OfType<Texture2D>(), static t => Assert.False(string.IsNullOrEmpty(t.m_Name)));
            Assert.All(allObjects.OfType<AudioClip>(), static a => Assert.False(string.IsNullOrEmpty(a.m_Name)));
            Assert.All(allObjects.OfType<VideoClip>(), static v => Assert.False(string.IsNullOrEmpty(v.m_Name)));

            var mocAssets = allObjects.OfType<TextAsset>()
                .Where(static ta => ta.m_Name.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(setsCount, mocAssets.Count);
            foreach (var moc in mocAssets)
            {
                Assert.True(CubismMoc3Parser.TryParse(moc.m_Script, out var header, out string? error), error);
                Assert.NotNull(header);
                Assert.Equal(4, header!.FormatVersion);
                Assert.True(header.IsVerifiedVersion);
            }

            var live2dResult = Live2DExporter.ExportModels(manager.assetsFileList, live2dOutDir);
            Assert.True(live2dResult.Models.Count >= setsCount, $"Expected at least {setsCount} discovered Live2D models, got {live2dResult.Models.Count}.");
        }

        [Fact]
        public void ReferenceGraphTopologies_AllTenTopologiesAndOneMillionRelationsVerified()
        {
            using var ws = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-graphs");
            string graphDir = ws.CreateSubdirectory("combined");

            var summary = LargeScaleReferenceGraphGenerator.GenerateCombinedGraphDataset(
                graphDir,
                baseNodeCount: 64,
                seed: 0x91A0_0001_0002_0003UL);

            using (var manager = new AssetsManager
            {
                InstanceDisableMemoryPressureCheck = true,
                AutoLoadExternalDependencies = true
            })
            {
                manager.LoadFolder(graphDir);
                Assert.Equal(2, manager.assetsFileList.Count);

                var graph = AssetDependencyGraph.Build(
                    manager.assetsFileList,
                    new DependencyGraphBuildOptions { BaseDirectory = graphDir });

                var primaryFile = manager.assetsFileList.First(f => string.Equals(f.fileName, summary.PrimaryFileName, StringComparison.OrdinalIgnoreCase));
                string primaryScope = graph.GetFileScopeKey(primaryFile);

                var headKey = new ScopedAssetKey(primaryScope, summary.DeepChainHeadPathId);
                var deepDeps = graph.GetTransitiveDependencies(headKey, maxDepth: summary.DeepChainDepth + 10);
                Assert.True(deepDeps.Count >= summary.DeepChainDepth, $"Expected transitive depth >= {summary.DeepChainDepth}, got {deepDeps.Count}.");

                var circularEdges = graph.Edges.Where(static e => e.ResolutionStatus == DependencyResolutionStatus.Circular).ToList();
                Assert.NotEmpty(circularEdges);

                var sharedResources = graph.GetSharedResources(minConsumerCount: 10);
                Assert.Contains(sharedResources, static s => s.Node.Name == "SharedHub_A");
                Assert.Contains(sharedResources, static s => s.Node.Name == "SharedHub_B");

                var orphans = graph.GetOrphanNodes();
                Assert.True(orphans.Count >= summary.OrphanCount, $"Expected at least {summary.OrphanCount} orphans, got {orphans.Count}.");

                var broken = graph.GetBrokenEdges();
                Assert.True(broken.Count >= summary.BrokenReferenceCount, $"Expected at least {summary.BrokenReferenceCount} broken edges, got {broken.Count}.");

                var externalEdges = graph.Edges.Where(static e =>
                    e.Target.HasValue
                    && e.ResolutionStatus == DependencyResolutionStatus.Resolved
                    && !string.Equals(e.Source.FileScopeKey, e.Target.Value.FileScopeKey, StringComparison.OrdinalIgnoreCase)).ToList();
                Assert.True(externalEdges.Count >= summary.ExternalReferenceCount, $"Expected at least {summary.ExternalReferenceCount} cross-file edges, got {externalEdges.Count}.");

                var rootNode = graph.FindNodesByName("SubgraphRoot_0000").Single();
                var leafKey = new ScopedAssetKey(primaryScope, summary.ReusedSubgraphSharedLeafPathId);
                var paths = graph.ExplainReferencePaths(rootNode.Key, leafKey, maxPaths: 4, maxDepth: 6);
                Assert.True(paths.Count >= 2, $"Expected diamond reused subgraph to yield >= 2 paths, got {paths.Count}.");

                _output.WriteLine($"Combined graph: nodes={graph.NodeCount}, edges={graph.EdgeCount}, circular={circularEdges.Count}, orphans={orphans.Count}, broken={broken.Count}, external={externalEdges.Count}, diamondPaths={paths.Count}");
            }

            string denseDir = ws.CreateSubdirectory("dense");
            var denseSummary = LargeScaleReferenceGraphGenerator.GenerateTopology(
                denseDir,
                ReferenceGraphTopology.DenseGraphs,
                baseNodeCount: 64,
                seed: 0x91A0_0001_0002_0004UL);
            using (var manager = new AssetsManager { InstanceDisableMemoryPressureCheck = true })
            {
                manager.LoadFolder(denseDir);
                Assert.Single(manager.assetsFileList);
                var denseGraph = AssetDependencyGraph.Build(
                    manager.assetsFileList,
                    new DependencyGraphBuildOptions { BaseDirectory = denseDir });
                Assert.Equal(denseSummary.DenseNodeCount, denseGraph.NodeCount);
                double denseAvgOutDegree = (double)denseGraph.EdgeCount / denseGraph.NodeCount;
                Assert.True(denseAvgOutDegree >= 4.0, $"Expected dense graph average out-degree >= 4.0, got {denseAvgOutDegree:0.00}.");
                Assert.All(
                    denseGraph.Edges,
                    static e => Assert.True(
                        e.Target.HasValue && e.ResolutionStatus is DependencyResolutionStatus.Resolved or DependencyResolutionStatus.Circular,
                        $"Unexpected unresolved edge in dense graph: {e.ResolutionStatus} ({e.Reason})."));
                _output.WriteLine($"Dense graph: nodes={denseGraph.NodeCount}, edges={denseGraph.EdgeCount}, avgOutDegree={denseAvgOutDegree:0.00}");
            }

            string sparseDir = ws.CreateSubdirectory("sparse");
            var sparseSummary = LargeScaleReferenceGraphGenerator.GenerateTopology(
                sparseDir,
                ReferenceGraphTopology.SparseGraphs,
                baseNodeCount: 64,
                seed: 0x91A0_0001_0002_0005UL);
            using (var manager = new AssetsManager { InstanceDisableMemoryPressureCheck = true })
            {
                manager.LoadFolder(sparseDir);
                Assert.Single(manager.assetsFileList);
                var sparseGraph = AssetDependencyGraph.Build(
                    manager.assetsFileList,
                    new DependencyGraphBuildOptions { BaseDirectory = sparseDir });
                Assert.Equal(sparseSummary.SparseNodeCount, sparseGraph.NodeCount);
                double sparseAvgOutDegree = (double)sparseGraph.EdgeCount / sparseGraph.NodeCount;
                Assert.InRange(sparseAvgOutDegree, 0.5, 2.0);
                Assert.Empty(sparseGraph.GetBrokenEdges());
                _output.WriteLine($"Sparse graph: nodes={sparseGraph.NodeCount}, edges={sparseGraph.EdgeCount}, avgOutDegree={sparseAvgOutDegree:0.00}");
            }

            string cacheDir = ws.CreateSubdirectory("sqlite-cache");
            string projectDir = ws.CreateSubdirectory("sqlite-project");
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            const long oneMillion = 1_000_000L;
            var sw = Stopwatch.StartNew();
            long persistedCount = LargeScaleReferenceGraphGenerator.StreamMillionsOfRelationsIntoSqlite(
                cache,
                projectDir,
                signature: "ls-one-million-edges",
                relationCount: oneMillion,
                nodeCount: 50_000,
                seed: 0x0100_0000_0000_0001UL,
                batchSize: LargeScaleReferenceGraphGenerator.DefaultRelationBatchSize);
            sw.Stop();

            Assert.Equal(oneMillion, persistedCount);
            _output.WriteLine($"SQLite 1M AssetEdges stream + commit: {sw.Elapsed.TotalMilliseconds:0.0} ms");
        }

        [Fact]
        public void ProfilesCapacityPreflightAndAutoCleanup_HandlesErrorsAndCancellationCleanly()
        {
            foreach (var profile in Enum.GetValues<BenchmarkProfileKind>())
            {
                var cfg = LargeScaleProfileConfig.FromProfileAndEnvironment(profile, _ => null);
                Assert.Equal(profile, cfg.Profile);
                Assert.NotEmpty(cfg.AssetCountTiers);
                Assert.NotEmpty(cfg.PhysicalLayouts);
                Assert.NotEmpty(cfg.LogicalSizeTiersBytes);
                Assert.NotEmpty(cfg.GraphTopologies);
            }

            var envMap = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ASSETSTUDIO_SCALE_PROFILE"] = "Large",
                ["ASSETSTUDIO_SCALE_ASSET_COUNT"] = "50000",
                ["ASSETSTUDIO_SCALE_LOGICAL_SIZE"] = "2GB",
                ["ASSETSTUDIO_SCALE_LAYOUT"] = "SplitNFiles",
                ["ASSETSTUDIO_SCALE_STORAGE_MODE"] = "AddressingCapacity",
                ["ASSETSTUDIO_SCALE_SEED"] = "0x1234",
                ["ASSETSTUDIO_SCALE_ENDURANCE_SECONDS"] = "15"
            };
            var overridden = LargeScaleProfileConfig.FromProfileAndEnvironment(
                BenchmarkProfileKind.Smoke,
                key => envMap.TryGetValue(key, out string? v) ? v : null);
            Assert.Equal(BenchmarkProfileKind.Large, overridden.Profile);
            Assert.Equal(new[] { 50_000L }, overridden.AssetCountTiers.ToArray());
            Assert.Equal(new[] { 2L * GiB }, overridden.LogicalSizeTiersBytes.ToArray());
            Assert.Equal(new[] { PhysicalLayoutScenario.SplitNFiles }, overridden.PhysicalLayouts.ToArray());
            Assert.Equal(BenchmarkExecutionKind.AddressingCapacity, overridden.StorageMode);
            Assert.Equal(0x1234UL, overridden.Seed);
            Assert.Equal(15, overridden.EnduranceDurationSeconds);

            using (var ws = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-cap"))
            {
                var feasible = HostCapacityVerifier.Check(
                    ws.Root,
                    new CapacityRequirement(1L * MiB, 1L * MiB, 1L * MiB, RequiresSparseFiles: false, Requires64BitProcess: false));
                Assert.True(feasible.CanExecute);

                var runner = new LargeScaleBenchmarkRunner();
                var report = LargeScaleBenchmarkReport.CreateForCurrentHost(BenchmarkProfileKind.Smoke, overridden.Seed);
                var diskEntry = runner.RunCustomCapacityGatedScenario(
                    "impossible-disk",
                    "Impossible 100 TiB physical disk",
                    BenchmarkExecutionKind.MaterializedThroughput,
                    new CapacityRequirement(100L * TiB, 100L * TiB, 1L * MiB, RequiresSparseFiles: false, Requires64BitProcess: true),
                    overridden,
                    (_, _) => throw new InvalidOperationException("Must not execute."));
                var ramEntry = runner.RunCustomCapacityGatedScenario(
                    "impossible-ram",
                    "Impossible 100 TiB RAM",
                    BenchmarkExecutionKind.AddressingCapacity,
                    new CapacityRequirement(0L, 0L, 100L * TiB, RequiresSparseFiles: false, Requires64BitProcess: true),
                    overridden,
                    (_, _) => throw new InvalidOperationException("Must not execute."));

                Assert.Equal(ScenarioRunStatus.NotExecutedInsufficientCapacity, diskEntry.Status);
                Assert.Equal(ScenarioRunStatus.NotExecutedInsufficientCapacity, ramEntry.Status);
                Assert.False(string.IsNullOrWhiteSpace(diskEntry.UnavailableReason));
                Assert.False(string.IsNullOrWhiteSpace(ramEntry.UnavailableReason));

                report.Entries.Add(diskEntry);
                report.Entries.Add(ramEntry);
                string json = report.ToJson();
                string md = report.ToMarkdown();
                Assert.Contains("NotExecutedInsufficientCapacity", json, StringComparison.Ordinal);
                Assert.Contains("Scenarios Not Executed (Insufficient Capacity)", md, StringComparison.Ordinal);
                Assert.Contains("impossible-disk", md, StringComparison.Ordinal);
                Assert.Contains("impossible-ram", md, StringComparison.Ordinal);
            }

            string normalRoot;
            using (var normalWs = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-clean-ok"))
            {
                normalRoot = normalWs.Root;
                File.WriteAllBytes(normalWs.GetPath("temp.bin"), new byte[64]);
            }
            Assert.False(Directory.Exists(normalRoot));

            string exceptionRoot = string.Empty;
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using var errWs = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-clean-err");
                exceptionRoot = errWs.Root;
                File.WriteAllBytes(errWs.GetPath("temp.bin"), new byte[64]);
                throw new InvalidOperationException("Simulated failure.");
            }));
            Assert.False(Directory.Exists(exceptionRoot));

            string cancelledRoot = string.Empty;
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
            {
                using var cancelWs = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-clean-cancel");
                cancelledRoot = cancelWs.Root;
                _ = LargeScaleSyntheticDatasetGenerator.Generate(
                    cancelWs,
                    new LargeScaleDatasetOptions
                    {
                        AssetCount = 500,
                        Layout = PhysicalLayoutScenario.FewFilesManyObjects,
                        Seed = 42UL
                    },
                    cts.Token);
            });
            Assert.False(Directory.Exists(cancelledRoot));
        }

        [Fact]
        public void LargeScaleBenchmarkProfile_RunsConfiguredProfileAndWritesReport()
        {
            using var outWs = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-report");
            string? explicitOut = Environment.GetEnvironmentVariable("ASSETSTUDIO_SCALE_OUTPUT_DIR")
                ?? Environment.GetEnvironmentVariable("ASSETSTUDIO_BENCHMARK_OUTPUT_DIR");

            var baseConfig = LargeScaleProfileConfig.FromProfileAndEnvironment(BenchmarkProfileKind.Smoke);
            var config = new LargeScaleProfileConfig
            {
                Profile = baseConfig.Profile,
                AssetCountTiers = baseConfig.AssetCountTiers,
                PhysicalLayouts = baseConfig.PhysicalLayouts,
                LogicalSizeTiersBytes = baseConfig.LogicalSizeTiersBytes,
                GraphTopologies = baseConfig.GraphTopologies,
                StorageMode = baseConfig.StorageMode,
                WarmupIterations = baseConfig.WarmupIterations,
                MeasuredIterations = baseConfig.MeasuredIterations,
                EnduranceDurationSeconds = baseConfig.EnduranceDurationSeconds,
                OutputDirectory = string.IsNullOrWhiteSpace(explicitOut) ? outWs.Root : Path.GetFullPath(explicitOut),
                Seed = baseConfig.Seed,
                MaxRamFraction = baseConfig.MaxRamFraction,
                MaxDiskFraction = baseConfig.MaxDiskFraction
            };

            var runner = new LargeScaleBenchmarkRunner();
            var report = runner.Run(config);
            Assert.NotEmpty(report.Entries);

            foreach (var entry in report.Entries)
            {
                if (entry.Status == ScenarioRunStatus.NotExecutedInsufficientCapacity)
                {
                    Assert.False(string.IsNullOrWhiteSpace(entry.UnavailableReason));
                }
                else
                {
                    Assert.Equal(ScenarioRunStatus.Passed, entry.Status);
                    Assert.True(entry.IntegrityPassed, $"{entry.ScenarioId}: {entry.IntegrityDetails}");
                }
            }

            string jsonPath = Path.Combine(config.OutputDirectory, "large-scale-report.json");
            string mdPath = Path.Combine(config.OutputDirectory, "large-scale-summary.md");
            Assert.True(File.Exists(jsonPath));
            Assert.True(File.Exists(mdPath));
            Assert.True(new FileInfo(jsonPath).Length > 0);
            Assert.True(new FileInfo(mdPath).Length > 0);

            _output.WriteLine($"Profile {config.Profile}: {report.Entries.Count} scenarios executed/reported.");
        }

        private static long VerifySparseResourceFileAndProbes(
            string filePath,
            long expectedLength,
            IReadOnlyList<ResourceProbeLocation> allProbes,
            LogicalSizePreset tier)
        {
            long actualLength = new FileInfo(filePath).Length;
            Assert.Equal(expectedLength, actualLength);
            Assert.True(SparseFileSupport.TryGetPhysicalAllocatedBytes(filePath, out long physicalBytes));
            Assert.True(
                physicalBytes < MaxSparsePhysicalBytes,
                $"Expected sparse file physical bytes < 16 MiB for {tier} ({Path.GetFileName(filePath)}), got {physicalBytes:N0}.");

            var fileProbes = allProbes
                .Where(p => string.Equals(p.AbsoluteFilePath, filePath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.NotEmpty(fileProbes);

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var br = new BinaryReader(fs))
            using (var subStream = new SubStream(fs, 0L, actualLength))
            {
                byte[] buf = new byte[LargeScaleSyntheticDatasetGenerator.DefaultProbeBlockBytes];
                foreach (var probe in fileProbes)
                {
                    var rr = new ResourceReader(br, probe.Offset, probe.Length);
                    using (var session = rr.OpenReadSession())
                    {
                        int read = session.ReadSegment(0L, buf, 0, probe.Length);
                        Assert.Equal(probe.Length, read);
                        Assert.Equal(probe.ExpectedSha256Hex, LargeScaleSyntheticDatasetGenerator.ComputeSha256Hex(buf.AsSpan(0, read)));
                    }

                    int subRead = subStream.ReadAt(probe.Offset, buf.AsSpan(0, probe.Length));
                    Assert.Equal(probe.Length, subRead);
                    Assert.Equal(probe.ExpectedSha256Hex, LargeScaleSyntheticDatasetGenerator.ComputeSha256Hex(buf.AsSpan(0, subRead)));
                }
            }

            return physicalBytes;
        }

        private static void VerifySparseBundleProbes(
            string workspaceRoot,
            string bundlePath,
            GeneratedDatasetManifest manifest,
            int expectedObjectCount)
        {
            using var reader = new FileReader(bundlePath);
            var bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: true,
                limits: null,
                memoryBudget: null,
                readLargeBundlesInPlace: true);

            try
            {
                Assert.Equal(2, bundle.fileList.Length);
                var serializedEntry = bundle.fileList[0];
                using (var innerReader = new FileReader(Path.Combine(workspaceRoot, serializedEntry.fileName), serializedEntry.stream))
                using (var tempManager = new AssetsManager { InstanceDisableMemoryPressureCheck = true })
                {
                    var sf = new SerializedFile(innerReader, tempManager);
                    Assert.Equal(expectedObjectCount, sf.m_Objects.Count);
                }

                var tailEntry = bundle.fileList[1];
                byte[] buf = new byte[LargeScaleSyntheticDatasetGenerator.DefaultProbeBlockBytes];
                foreach (var probe in manifest.SparseBundleProbes)
                {
                    int read;
                    if (tailEntry.stream is SubStream sub)
                    {
                        read = sub.ReadAt(probe.SubStreamOffset, buf.AsSpan(0, probe.Length));
                    }
                    else
                    {
                        tailEntry.stream.Position = probe.SubStreamOffset;
                        read = tailEntry.stream.Read(buf, 0, probe.Length);
                    }

                    Assert.Equal(probe.Length, read);
                    Assert.Equal(probe.ExpectedSha256Hex, LargeScaleSyntheticDatasetGenerator.ComputeSha256Hex(buf.AsSpan(0, read)));
                }
            }
            finally
            {
                for (int i = 0; i < bundle.fileList.Length; i++)
                {
                    bundle.fileList[i].stream?.Dispose();
                }

                bundle.BlocksStream?.Dispose();
            }
        }

        private static void VerifyLoadedResourceProbes(AssetsManager manager, GeneratedDatasetManifest manifest)
        {
            Assert.NotEmpty(manifest.ResourceProbes);
            var loadedObjects = manager.assetsFileList.SelectMany(static f => f.Objects).ToDictionary(static o => o.m_PathID);
            byte[] buffer = new byte[LargeScaleSyntheticDatasetGenerator.DefaultProbeBlockBytes];

            foreach (var probe in manifest.ResourceProbes)
            {
                Assert.True(loadedObjects.TryGetValue(probe.AssetPathId, out var obj), $"Missing object {probe.AssetPathId} for probe {probe.RelativeFilePath}.");
                ResourceReader? reader = obj switch
                {
                    Texture2D tex => tex.image_data,
                    AudioClip audio => audio.m_AudioData,
                    VideoClip video => video.m_VideoData,
                    _ => null
                };
                Assert.NotNull(reader);
                using var session = reader!.OpenReadSession();
                int read = session.ReadSegment(0L, buffer, 0, probe.Length);
                Assert.Equal(probe.Length, read);
                Assert.Equal(probe.ExpectedSha256Hex, LargeScaleSyntheticDatasetGenerator.ComputeSha256Hex(buffer.AsSpan(0, read)));
            }
        }
    }
}
