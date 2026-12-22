#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.Editing;
using AssetStudio.Indexing;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public sealed class LargeScaleBenchmarkRunner
    {
        private const long MiB = 1024L * 1024L;
        private const long BytesPerArenaRecordEstimate = 320L;
        private const long SparseOverheadDiskBytes = 64L * MiB;

        public LargeScaleBenchmarkReport Run(
            LargeScaleProfileConfig config,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(config);
            var report = LargeScaleBenchmarkReport.CreateForCurrentHost(config.Profile, config.Seed);

            foreach (long assetCount in config.AssetCountTiers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.Entries.Add(RunAddressingCapacityScenario(config, assetCount, cancellationToken));
            }

            foreach (var layout in config.PhysicalLayouts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long targetAssets = config.AssetCountTiers.Count > 0 ? config.AssetCountTiers[0] : (long)AssetCountPreset.Count1K;
                long targetSize = config.LogicalSizeTiersBytes.Count > 0 ? config.LogicalSizeTiersBytes[0] : LogicalSizePreset.Size100MB.ToBytes();
                report.Entries.Add(RunLayoutScenario(config, layout, targetAssets, targetSize, cancellationToken));
            }

            foreach (long logicalSizeBytes in config.LogicalSizeTiersBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.Entries.Add(RunLogicalSizeScenario(config, logicalSizeBytes, cancellationToken));
            }

            foreach (var topology in config.GraphTopologies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.Entries.Add(RunGraphTopologyScenario(config, topology, cancellationToken));
            }

            if (config.Profile == BenchmarkProfileKind.Endurance && config.EnduranceDurationSeconds > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.Entries.Add(RunEnduranceScenario(config, cancellationToken));
            }

            if (!string.IsNullOrWhiteSpace(config.OutputDirectory))
            {
                Directory.CreateDirectory(config.OutputDirectory);
                report.WriteJson(Path.Combine(config.OutputDirectory, "large-scale-report.json"));
                report.WriteMarkdown(Path.Combine(config.OutputDirectory, "large-scale-summary.md"));
            }

            return report;
        }

        public LargeScaleScenarioReportEntry RunCustomCapacityGatedScenario(
            string scenarioId,
            string displayName,
            BenchmarkExecutionKind executionKind,
            CapacityRequirement requirement,
            LargeScaleProfileConfig config,
            Action<ScopedBenchmarkWorkspace, LargeScaleScenarioReportEntry> workload,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scenarioId);
            ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
            ArgumentNullException.ThrowIfNull(requirement);
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(workload);

            var entry = new LargeScaleScenarioReportEntry
            {
                ScenarioId = scenarioId,
                DisplayName = displayName,
                ExecutionKind = executionKind,
                LogicalSizeBytes = requirement.RequiredLogicalDiskBytes
            };

            using var workspace = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-gated");
            var capacity = HostCapacityVerifier.Check(
                workspace.Root,
                requirement,
                config.MaxDiskFraction,
                config.MaxRamFraction);
            AttachCapacityMetadata(entry, capacity);

            if (!capacity.CanExecute)
            {
                entry.Status = ScenarioRunStatus.NotExecutedInsufficientCapacity;
                entry.UnavailableReason = capacity.UnavailableReason;
                return entry;
            }

            ExecuteMeasuredWorkload(workspace, entry, config.WarmupIterations, config.MeasuredIterations, () =>
            {
                workspace.ThrowIfCancellationRequested(cancellationToken);
                workload(workspace, entry);
            });

            return entry;
        }

        private static LargeScaleScenarioReportEntry RunAddressingCapacityScenario(
            LargeScaleProfileConfig config,
            long assetCount,
            CancellationToken ct)
        {
            string label = AssetCountPresets.FormatCount(assetCount);
            var entry = new LargeScaleScenarioReportEntry
            {
                ScenarioId = $"addressing-{label.ToLowerInvariant()}",
                DisplayName = $"Addressing capacity ({label} procedural records)",
                ExecutionKind = BenchmarkExecutionKind.AddressingCapacity,
                AssetCount = assetCount,
                FileCount = 32
            };

            long estimatedRamBytes = Math.Max(64L * MiB, checked(assetCount * BytesPerArenaRecordEstimate));
            var requirement = new CapacityRequirement(
                RequiredPhysicalDiskBytes: 0L,
                RequiredLogicalDiskBytes: 0L,
                RequiredRamBytes: estimatedRamBytes,
                RequiresSparseFiles: false,
                Requires64BitProcess: assetCount >= 1_000_000L);

            using var workspace = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-addr");
            var check = HostCapacityVerifier.Check(workspace.Root, requirement, config.MaxDiskFraction, config.MaxRamFraction);
            AttachCapacityMetadata(entry, check);
            if (!check.CanExecute)
            {
                entry.Status = ScenarioRunStatus.NotExecutedInsufficientCapacity;
                entry.UnavailableReason = check.UnavailableReason;
                return entry;
            }

            var distribution = AssetTypeDistributionProfile.CreateBalancedDefault();
            ExecuteMeasuredWorkload(workspace, entry, config.WarmupIterations, Math.Max(1, config.MeasuredIterations), () =>
            {
                var index = new ProjectIndex();
                long inserted = LargeScaleSyntheticDatasetGenerator.PopulateProceduralIndexStreaming(
                    index,
                    assetCount,
                    config.Seed,
                    distribution,
                    ct);
                entry.VerifiedAssetCount = index.Count;
                bool ok = inserted == assetCount && index.Count == assetCount;
                entry.IntegrityPassed = ok;
                entry.IntegrityDetails = ok ? $"Indexed {index.Count:N0} records." : $"Expected {assetCount:N0}, got {index.Count:N0}.";
                index.Clear();
            });

            if (entry.ElapsedMs is { Median: > 0 })
            {
                entry.AssetsPerSecond = assetCount / (entry.ElapsedMs.Median / 1000.0);
            }

            return entry;
        }

        private static LargeScaleScenarioReportEntry RunLayoutScenario(
            LargeScaleProfileConfig config,
            PhysicalLayoutScenario layout,
            long assetCount,
            long logicalSizeBytes,
            CancellationToken ct)
        {
            long effectiveAssets = Math.Min(assetCount, layout == PhysicalLayoutScenario.ThousandsOfSmallBundles ? 250L : assetCount);
            int fileHint = layout switch
            {
                PhysicalLayoutScenario.ThousandsOfSmallBundles => 250,
                PhysicalLayoutScenario.ManyFilesFewObjects => 32,
                PhysicalLayoutScenario.FewFilesManyObjects => 2,
                PhysicalLayoutScenario.GiantIndividualBundles => 1,
                _ => 4
            };
            bool sparseRequested = config.StorageMode is BenchmarkExecutionKind.SparseFiles or BenchmarkExecutionKind.AddressingCapacity;
            bool useSparse = (layout is PhysicalLayoutScenario.GiantIndividualBundles or PhysicalLayoutScenario.ResSAndResourceFiles)
                && sparseRequested;

            long effectiveLogicalBytes = layout is PhysicalLayoutScenario.GiantIndividualBundles or PhysicalLayoutScenario.ResSAndResourceFiles
                ? logicalSizeBytes
                : 0L;

            var executionKind = config.StorageMode == BenchmarkExecutionKind.AddressingCapacity && useSparse
                ? BenchmarkExecutionKind.AddressingCapacity
                : useSparse
                    ? BenchmarkExecutionKind.SparseFiles
                    : BenchmarkExecutionKind.MaterializedThroughput;

            var entry = new LargeScaleScenarioReportEntry
            {
                ScenarioId = $"layout-{layout.ToString().ToLowerInvariant()}",
                DisplayName = $"Physical layout: {layout}",
                ExecutionKind = executionKind,
                Layout = layout,
                AssetCount = effectiveAssets,
                LogicalSizeBytes = effectiveLogicalBytes
            };

            long requiredLogical = layout == PhysicalLayoutScenario.ResSAndResourceFiles
                ? SafeMultiplyAndAdd(effectiveLogicalBytes, 2L, 0L)
                : effectiveLogicalBytes;
            long requiredPhysical = useSparse
                ? SparseOverheadDiskBytes
                : layout switch
                {
                    PhysicalLayoutScenario.ResSAndResourceFiles => SafeMultiplyAndAdd(effectiveLogicalBytes, 2L, SparseOverheadDiskBytes),
                    PhysicalLayoutScenario.GiantIndividualBundles => SafeMultiplyAndAdd(effectiveLogicalBytes, 3L, SparseOverheadDiskBytes),
                    _ => Math.Max(SparseOverheadDiskBytes, effectiveLogicalBytes)
                };

            var requirement = new CapacityRequirement(
                RequiredPhysicalDiskBytes: requiredPhysical,
                RequiredLogicalDiskBytes: requiredLogical,
                RequiredRamBytes: 128L * MiB,
                RequiresSparseFiles: useSparse,
                Requires64BitProcess: effectiveLogicalBytes >= 4L * 1024L * 1024L * 1024L);

            using var workspace = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-layout");
            var check = HostCapacityVerifier.Check(workspace.Root, requirement, config.MaxDiskFraction, config.MaxRamFraction);
            AttachCapacityMetadata(entry, check);
            if (!check.CanExecute)
            {
                entry.Status = ScenarioRunStatus.NotExecutedInsufficientCapacity;
                entry.UnavailableReason = check.UnavailableReason;
                return entry;
            }

            var options = new LargeScaleDatasetOptions
            {
                AssetCount = effectiveAssets,
                Layout = layout,
                LogicalSizeBytes = effectiveLogicalBytes > 0 ? effectiveLogicalBytes : LogicalSizePreset.Size100MB.ToBytes(),
                ExecutionKind = executionKind,
                Seed = config.Seed,
                FileCountHint = fileHint,
                NestingDepth = 12,
                SplitPartCount = 4,
                UseSparseFiles = useSparse,
                BundleCompression = layout == PhysicalLayoutScenario.GiantIndividualBundles && useSparse
                    ? UnityFsCompressionMode.None
                    : UnityFsCompressionMode.Lz4
            };

            ExecuteMeasuredWorkload(workspace, entry, warmupIterations: 0, measuredIterations: 1, () =>
            {
                var manifest = LargeScaleSyntheticDatasetGenerator.Generate(workspace, options, ct);
                entry.FileCount = manifest.FileCount;
                entry.LogicalSizeBytes = manifest.LogicalSizeBytes;
                entry.PhysicalDiskBytes = manifest.PhysicalDiskBytes;

                using var manager = new AssetsManager
                {
                    InstanceDisableMemoryPressureCheck = true,
                    AutoLoadExternalDependencies = layout == PhysicalLayoutScenario.SharedExternalFiles,
                    LazyLoading = useSparse
                };
                manager.LoadFolder(manifest.RootDirectory, ct);

                long loadedObjects = 0L;
                for (int i = 0; i < manager.assetsFileList.Count; i++)
                {
                    loadedObjects += manager.assetsFileList[i].m_Objects.Count;
                }

                entry.VerifiedAssetCount = loadedObjects;
                bool ok = manager.assetsFileList.Count > 0 && loadedObjects > 0;
                entry.IntegrityPassed = ok;
                entry.IntegrityDetails = ok
                    ? $"Loaded {manager.assetsFileList.Count} serialized files, {loadedObjects:N0} objects."
                    : "No serialized files or objects loaded.";
            });

            if (entry.ElapsedMs is { Median: > 0 })
            {
                entry.AssetsPerSecond = entry.VerifiedAssetCount / (entry.ElapsedMs.Median / 1000.0);
                if (entry.PhysicalDiskBytes > 0)
                {
                    entry.MegabytesPerSecond = (entry.PhysicalDiskBytes / (double)MiB) / (entry.ElapsedMs.Median / 1000.0);
                }
            }

            return entry;
        }

        private static LargeScaleScenarioReportEntry RunLogicalSizeScenario(
            LargeScaleProfileConfig config,
            long logicalSizeBytes,
            CancellationToken ct)
        {
            string formatted = LogicalSizePresets.FormatLogicalSize(logicalSizeBytes);
            var executionKind = config.StorageMode;
            bool useSparse = executionKind is BenchmarkExecutionKind.SparseFiles or BenchmarkExecutionKind.AddressingCapacity;
            long expectedFileLength = Math.Max(LargeScaleSyntheticDatasetGenerator.DefaultProbeBlockBytes * 4L, logicalSizeBytes);
            long requiredLogical = SafeMultiplyAndAdd(expectedFileLength, 2L, 0L);
            long requiredPhysical = useSparse
                ? SparseOverheadDiskBytes
                : SafeMultiplyAndAdd(expectedFileLength, 2L, SparseOverheadDiskBytes);

            var entry = new LargeScaleScenarioReportEntry
            {
                ScenarioId = $"size-{formatted.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant()}-{executionKind.ToString().ToLowerInvariant()}",
                DisplayName = $"Logical size {formatted} ({executionKind})",
                ExecutionKind = executionKind,
                Layout = PhysicalLayoutScenario.ResSAndResourceFiles,
                LogicalSizeBytes = requiredLogical
            };

            var requirement = new CapacityRequirement(
                RequiredPhysicalDiskBytes: requiredPhysical,
                RequiredLogicalDiskBytes: requiredLogical,
                RequiredRamBytes: 128L * MiB,
                RequiresSparseFiles: useSparse,
                Requires64BitProcess: logicalSizeBytes >= 4L * 1024L * 1024L * 1024L);

            using var workspace = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-size");
            var check = HostCapacityVerifier.Check(workspace.Root, requirement, config.MaxDiskFraction, config.MaxRamFraction);
            AttachCapacityMetadata(entry, check);
            if (!check.CanExecute)
            {
                entry.Status = ScenarioRunStatus.NotExecutedInsufficientCapacity;
                entry.UnavailableReason = check.UnavailableReason;
                return entry;
            }

            var options = new LargeScaleDatasetOptions
            {
                AssetCount = 16,
                Layout = PhysicalLayoutScenario.ResSAndResourceFiles,
                LogicalSizeBytes = logicalSizeBytes,
                ExecutionKind = executionKind,
                Seed = config.Seed,
                UseSparseFiles = useSparse
            };

            ExecuteMeasuredWorkload(workspace, entry, warmupIterations: 0, measuredIterations: 1, () =>
            {
                var manifest = LargeScaleSyntheticDatasetGenerator.Generate(workspace, options, ct);
                entry.FileCount = manifest.FileCount;
                entry.LogicalSizeBytes = manifest.LogicalSizeBytes;
                entry.PhysicalDiskBytes = manifest.PhysicalDiskBytes;
                entry.AssetCount = manifest.AssetCount;

                int verifiedProbes = 0;
                byte[] buffer = new byte[LargeScaleSyntheticDatasetGenerator.DefaultProbeBlockBytes];
                for (int i = 0; i < manifest.ResourceProbes.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var probe = manifest.ResourceProbes[i];
                    using var probeStream = new FileStream(probe.AbsoluteFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (executionKind == BenchmarkExecutionKind.AddressingCapacity && probeStream.Length != expectedFileLength)
                    {
                        throw new InvalidDataException(
                            $"Addressing length mismatch for {probe.RelativeFilePath}: expected {expectedFileLength:N0}, got {probeStream.Length:N0}.");
                    }

                    using var probeReader = new BinaryReader(probeStream);
                    var resourceReader = new ResourceReader(probeReader, offset: probe.Offset, size: probe.Length);
                    using var session = resourceReader.OpenReadSession();
                    int read = session.ReadSegment(0L, buffer, 0, probe.Length);
                    string actualHex = LargeScaleSyntheticDatasetGenerator.ComputeSha256Hex(buffer.AsSpan(0, read));
                    if (read != probe.Length || !string.Equals(actualHex, probe.ExpectedSha256Hex, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"Probe mismatch at {probe.RelativeFilePath}+{probe.Offset}.");
                    }

                    if (executionKind == BenchmarkExecutionKind.AddressingCapacity)
                    {
                        using var subStream = new SubStream(probeStream, 0L, probeStream.Length);
                        int subRead = subStream.ReadAt(probe.Offset, buffer.AsSpan(0, probe.Length));
                        string subHex = LargeScaleSyntheticDatasetGenerator.ComputeSha256Hex(buffer.AsSpan(0, subRead));
                        if (subRead != probe.Length || !string.Equals(subHex, probe.ExpectedSha256Hex, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException($"SubStream addressing mismatch at {probe.RelativeFilePath}+{probe.Offset}.");
                        }
                    }

                    verifiedProbes++;
                }

                entry.VerifiedAssetCount = verifiedProbes;
                entry.IntegrityPassed = verifiedProbes == manifest.ResourceProbes.Count && verifiedProbes > 0;
                entry.IntegrityDetails = executionKind == BenchmarkExecutionKind.AddressingCapacity
                    ? $"Verified {verifiedProbes} 64-bit addressing probe blocks (ResourceReader + SubStream) across {formatted}."
                    : $"Verified {verifiedProbes} probe blocks across {formatted}.";
            });

            if (entry.ElapsedMs is { Median: > 0 } && entry.PhysicalDiskBytes > 0)
            {
                entry.MegabytesPerSecond = (entry.PhysicalDiskBytes / (double)MiB) / (entry.ElapsedMs.Median / 1000.0);
            }

            return entry;
        }

        private static LargeScaleScenarioReportEntry RunGraphTopologyScenario(
            LargeScaleProfileConfig config,
            ReferenceGraphTopology topology,
            CancellationToken ct)
        {
            var entry = new LargeScaleScenarioReportEntry
            {
                ScenarioId = $"graph-{topology.ToString().ToLowerInvariant()}",
                DisplayName = $"Reference graph topology: {topology}",
                ExecutionKind = topology == ReferenceGraphTopology.MillionsOfRelations
                    ? BenchmarkExecutionKind.AddressingCapacity
                    : BenchmarkExecutionKind.MaterializedThroughput,
                Topology = topology
            };

            long relationTarget = config.Profile == BenchmarkProfileKind.Extreme
                ? 2_000_000L
                : 1_000_000L;
            int relationNodeCount = config.Profile == BenchmarkProfileKind.Extreme
                ? 100_000
                : 50_000;
            long requiredDisk = topology == ReferenceGraphTopology.MillionsOfRelations
                ? (relationTarget >= 2_000_000L ? 1024L * MiB : 512L * MiB)
                : 32L * MiB;
            long requiredRam = topology == ReferenceGraphTopology.MillionsOfRelations ? 256L * MiB : 128L * MiB;
            var requirement = new CapacityRequirement(
                RequiredPhysicalDiskBytes: requiredDisk,
                RequiredLogicalDiskBytes: requiredDisk,
                RequiredRamBytes: requiredRam,
                RequiresSparseFiles: false,
                Requires64BitProcess: false);

            using var workspace = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-graph");
            var check = HostCapacityVerifier.Check(workspace.Root, requirement, config.MaxDiskFraction, config.MaxRamFraction);
            AttachCapacityMetadata(entry, check);
            if (!check.CanExecute)
            {
                entry.Status = ScenarioRunStatus.NotExecutedInsufficientCapacity;
                entry.UnavailableReason = check.UnavailableReason;
                return entry;
            }

            ExecuteMeasuredWorkload(workspace, entry, warmupIterations: 0, measuredIterations: 1, () =>
            {
                if (topology == ReferenceGraphTopology.MillionsOfRelations)
                {
                    string cacheDir = workspace.CreateSubdirectory("sqlite-cache");
                    string projectDir = workspace.CreateSubdirectory("sqlite-project");
                    using var cache = new SQLiteProjectIndexCache(cacheDir);
                    string signature = "ls-graph-millions-sig";
                    long count = LargeScaleReferenceGraphGenerator.StreamMillionsOfRelationsIntoSqlite(
                        cache,
                        projectDir,
                        signature,
                        relationTarget,
                        nodeCount: relationNodeCount,
                        config.Seed,
                        ct,
                        batchSize: LargeScaleReferenceGraphGenerator.DefaultRelationBatchSize);
                    entry.AssetCount = relationNodeCount;
                    entry.VerifiedAssetCount = count;
                    entry.ExtraMetrics["relationTarget"] = relationTarget;
                    entry.IntegrityPassed = count == relationTarget;
                    entry.IntegrityDetails = $"Persisted {count:N0} edges into AssetEdges.";
                    return;
                }

                string graphDir = workspace.CreateSubdirectory("graph-data");
                var summary = LargeScaleReferenceGraphGenerator.GenerateTopology(graphDir, topology, 64, config.Seed, cancellationToken: ct);
                using var manager = new AssetsManager
                {
                    InstanceDisableMemoryPressureCheck = true,
                    AutoLoadExternalDependencies = topology == ReferenceGraphTopology.ExternalReferences
                };
                manager.LoadFolder(graphDir, ct);
                var graph = AssetDependencyGraph.Build(manager.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = graphDir });
                entry.AssetCount = graph.NodeCount;
                entry.FileCount = graph.FileCount;
                entry.VerifiedAssetCount = graph.EdgeCount;
                entry.IntegrityPassed = graph.NodeCount > 0;
                entry.IntegrityDetails = $"Nodes={graph.NodeCount}, Edges={graph.EdgeCount}, Broken={graph.GetBrokenEdges().Count}, Orphans={graph.GetOrphanNodes().Count}.";
            });

            return entry;
        }

        private static LargeScaleScenarioReportEntry RunEnduranceScenario(
            LargeScaleProfileConfig config,
            CancellationToken ct)
        {
            var entry = new LargeScaleScenarioReportEntry
            {
                ScenarioId = "endurance-cycle-stability",
                DisplayName = $"Endurance cycles ({config.EnduranceDurationSeconds}s)",
                ExecutionKind = BenchmarkExecutionKind.MaterializedThroughput,
                Layout = PhysicalLayoutScenario.FewFilesManyObjects,
                AssetCount = 500
            };

            var requirement = new CapacityRequirement(
                RequiredPhysicalDiskBytes: 32L * MiB,
                RequiredLogicalDiskBytes: 32L * MiB,
                RequiredRamBytes: 128L * MiB,
                RequiresSparseFiles: false,
                Requires64BitProcess: false);

            using var workspace = new ScopedBenchmarkWorkspace(prefix: "assetstudio-ls-endurance");
            var check = HostCapacityVerifier.Check(workspace.Root, requirement, config.MaxDiskFraction, config.MaxRamFraction);
            AttachCapacityMetadata(entry, check);
            if (!check.CanExecute)
            {
                entry.Status = ScenarioRunStatus.NotExecutedInsufficientCapacity;
                entry.UnavailableReason = check.UnavailableReason;
                return entry;
            }

            var options = new LargeScaleDatasetOptions
            {
                AssetCount = 500,
                Layout = PhysicalLayoutScenario.FewFilesManyObjects,
                ExecutionKind = BenchmarkExecutionKind.MaterializedThroughput,
                Seed = config.Seed,
                FileCountHint = 2
            };

            var manifest = LargeScaleSyntheticDatasetGenerator.Generate(workspace, options, ct);
            entry.FileCount = manifest.FileCount;
            entry.LogicalSizeBytes = manifest.LogicalSizeBytes;
            entry.PhysicalDiskBytes = manifest.PhysicalDiskBytes;

            var before = PerformanceBaselineTelemetry.CaptureSnapshot();
            var cycleTimes = new List<double>();
            long startHandles = before.HandleCount;
            long startManaged = before.ManagedHeapLiveBytes;
            long peakWs = before.NativeMemory.WorkingSetBytes;
            long peakPrivate = before.NativeMemory.PrivateBytes;
            long peakManaged = before.ManagedHeapLiveBytes;
            int cycles = 0;
            var totalWatch = Stopwatch.StartNew();
            var cycleWatch = new Stopwatch();

            while (totalWatch.Elapsed.TotalSeconds < config.EnduranceDurationSeconds || cycles == 0)
            {
                ct.ThrowIfCancellationRequested();
                cycleWatch.Restart();
                using (var manager = new AssetsManager { InstanceDisableMemoryPressureCheck = true })
                {
                    manager.LoadFolder(manifest.RootDirectory, ct);
                    int objCount = 0;
                    for (int i = 0; i < manager.assetsFileList.Count; i++)
                    {
                        objCount += manager.assetsFileList[i].m_Objects.Count;
                    }

                    entry.VerifiedAssetCount = objCount;
                    manager.Clear(resetSharedState: true);
                }

                cycleWatch.Stop();
                cycleTimes.Add(cycleWatch.Elapsed.TotalMilliseconds);
                cycles++;

                var sample = PerformanceBaselineTelemetry.CaptureSnapshot();
                peakWs = Math.Max(peakWs, sample.NativeMemory.WorkingSetBytes);
                peakPrivate = Math.Max(peakPrivate, sample.NativeMemory.PrivateBytes);
                peakManaged = Math.Max(peakManaged, sample.ManagedHeapLiveBytes);
            }

            var after = PerformanceBaselineTelemetry.CaptureSnapshot();
            entry.ElapsedMs = StatisticalSummary.Compute(cycleTimes, "ms", MeasurementSource.RuntimeMeasured);
            entry.PeakWorkingSetBytes = peakWs;
            entry.PeakPrivateBytes = peakPrivate;
            entry.PeakManagedHeapBytes = peakManaged;
            entry.TotalAllocatedBytes = Math.Max(0L, after.TotalAllocatedBytes - before.TotalAllocatedBytes);
            entry.Gen0Delta = after.Gen0Collections - before.Gen0Collections;
            entry.Gen1Delta = after.Gen1Collections - before.Gen1Collections;
            entry.Gen2Delta = after.Gen2Collections - before.Gen2Collections;
            entry.GcPauseDeltaMs = Math.Max(0.0, after.TotalGcPauseMs - before.TotalGcPauseMs);
            entry.LockContentionDelta = Math.Max(0L, after.LockContentionCount - before.LockContentionCount);
            entry.IoReadBytesDelta = Math.Max(0L, after.IoReadBytes - before.IoReadBytes);
            entry.IoWriteBytesDelta = Math.Max(0L, after.IoWriteBytes - before.IoWriteBytes);
            entry.ExtraMetrics["cyclesCompleted"] = cycles;
            entry.ExtraMetrics["handleDrift"] = after.HandleCount - startHandles;
            entry.ExtraMetrics["managedHeapDriftBytes"] = after.ManagedHeapLiveBytes - startManaged;
            entry.IntegrityPassed = cycles > 0 && entry.VerifiedAssetCount >= options.AssetCount;
            entry.IntegrityDetails = $"Completed {cycles} open/load/close cycles (handle drift={after.HandleCount - startHandles}).";
            entry.Status = entry.IntegrityPassed ? ScenarioRunStatus.Passed : ScenarioRunStatus.Failed;
            return entry;
        }

        private static void ExecuteMeasuredWorkload(
            ScopedBenchmarkWorkspace workspace,
            LargeScaleScenarioReportEntry entry,
            int warmupIterations,
            int measuredIterations,
            Action action)
        {
            var before = PerformanceBaselineTelemetry.CaptureSnapshot();
            var samplesMs = new List<double>(Math.Max(1, measuredIterations));
            long peakWs = before.NativeMemory.WorkingSetBytes;
            long peakPrivate = before.NativeMemory.PrivateBytes;
            long peakManaged = before.ManagedHeapLiveBytes;

            try
            {
                for (int w = 0; w < warmupIterations; w++)
                {
                    action();
                }

                var sw = new Stopwatch();
                for (int i = 0; i < Math.Max(1, measuredIterations); i++)
                {
                    sw.Restart();
                    action();
                    sw.Stop();
                    samplesMs.Add(sw.Elapsed.TotalMilliseconds);

                    var mid = PerformanceBaselineTelemetry.CaptureSnapshot();
                    peakWs = Math.Max(peakWs, Math.Max(mid.NativeMemory.WorkingSetBytes, mid.NativeMemory.PeakWorkingSetBytes));
                    peakPrivate = Math.Max(peakPrivate, mid.NativeMemory.PrivateBytes);
                    peakManaged = Math.Max(peakManaged, mid.ManagedHeapLiveBytes);
                }

                var after = PerformanceBaselineTelemetry.CaptureSnapshot();
                entry.ElapsedMs = StatisticalSummary.Compute(samplesMs, "ms", MeasurementSource.RuntimeMeasured);
                entry.PeakWorkingSetBytes = Math.Max(peakWs, after.NativeMemory.WorkingSetBytes);
                entry.PeakPrivateBytes = Math.Max(peakPrivate, after.NativeMemory.PrivateBytes);
                entry.PeakManagedHeapBytes = Math.Max(peakManaged, after.ManagedHeapLiveBytes);
                entry.TotalAllocatedBytes = Math.Max(0L, after.TotalAllocatedBytes - before.TotalAllocatedBytes);
                entry.Gen0Delta = after.Gen0Collections - before.Gen0Collections;
                entry.Gen1Delta = after.Gen1Collections - before.Gen1Collections;
                entry.Gen2Delta = after.Gen2Collections - before.Gen2Collections;
                entry.GcPauseDeltaMs = Math.Max(0.0, after.TotalGcPauseMs - before.TotalGcPauseMs);
                entry.LockContentionDelta = Math.Max(0L, after.LockContentionCount - before.LockContentionCount);
                entry.IoReadBytesDelta = Math.Max(0L, after.IoReadBytes - before.IoReadBytes);
                entry.IoWriteBytesDelta = Math.Max(0L, after.IoWriteBytes - before.IoWriteBytes);
                entry.Status = entry.IntegrityPassed ? ScenarioRunStatus.Passed : ScenarioRunStatus.Failed;
            }
            catch (OperationCanceledException)
            {
                entry.Status = ScenarioRunStatus.Failed;
                entry.IntegrityPassed = false;
                entry.IntegrityDetails = "Cancelled.";
                workspace.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                entry.Status = ScenarioRunStatus.Failed;
                entry.IntegrityPassed = false;
                entry.IntegrityDetails = $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        private static long SafeMultiplyAndAdd(long value, long factor, long overhead)
        {
            if (value <= 0L)
            {
                return overhead;
            }

            if (value > (long.MaxValue - overhead) / factor)
            {
                return long.MaxValue;
            }

            return (value * factor) + overhead;
        }

        private static void AttachCapacityMetadata(LargeScaleScenarioReportEntry entry, CapacityCheckResult capacity)
        {
            entry.ExtraMetrics["availableDiskBytes"] = capacity.AvailableDiskBytes;
            entry.ExtraMetrics["availableRamBytes"] = capacity.AvailableRamBytes;
            entry.ExtraMetrics["sparseSupported"] = capacity.SparseCapability.Supported;
            entry.ExtraMetrics["fileSystemDetails"] = capacity.SparseCapability.FileSystemDetails;
            entry.ExtraMetrics["is64BitProcess"] = capacity.Is64BitProcess;
        }
    }
}
