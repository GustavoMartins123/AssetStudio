#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio.Editing;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public enum AssetCountPreset : long
    {
        Count1K = 1_000L,
        Count10K = 10_000L,
        Count50K = 50_000L,
        Count100K = 100_000L,
        Count250K = 250_000L,
        Count500K = 500_000L,
        Count1M = 1_000_000L,
        Count2M = 2_000_000L,
        Count5M = 5_000_000L,
        Count10M = 10_000_000L
    }

    public static class AssetCountPresets
    {
        public static IReadOnlyList<long> StandardAssetCounts { get; } = new[]
        {
            (long)AssetCountPreset.Count1K,
            (long)AssetCountPreset.Count10K,
            (long)AssetCountPreset.Count50K,
            (long)AssetCountPreset.Count100K,
            (long)AssetCountPreset.Count250K,
            (long)AssetCountPreset.Count500K,
            (long)AssetCountPreset.Count1M,
            (long)AssetCountPreset.Count2M,
            (long)AssetCountPreset.Count5M,
            (long)AssetCountPreset.Count10M
        };

        public static string FormatCount(long count) => count switch
        {
            >= 1_000_000L when count % 1_000_000L == 0 => $"{count / 1_000_000L}M",
            >= 1_000L when count % 1_000L == 0 => $"{count / 1_000L}K",
            _ => count.ToString("N0", CultureInfo.InvariantCulture)
        };
    }

    public enum PhysicalLayoutScenario
    {
        FewFilesManyObjects,
        ManyFilesFewObjects,
        ThousandsOfSmallBundles,
        GiantIndividualBundles,
        DeeplyNestedDirectories,
        RepeatedFileNames,
        RepeatedContainers,
        DuplicateCabs,
        MultiFolderDistributed,
        SharedExternalFiles,
        ResSAndResourceFiles,
        SplitNFiles,
        NestedArchives
    }

    public enum LogicalSizePreset
    {
        Size100MB,
        Size1GB,
        Size5GB,
        Size10GB,
        Size25GB,
        Size50GB,
        Size100GB,
        Size250GB,
        Size500GB,
        Size1TB
    }

    public static class LogicalSizePresets
    {
        private const long KiB = 1024L;
        private const long MiB = 1024L * KiB;
        private const long GiB = 1024L * MiB;
        private const long TiB = 1024L * GiB;

        public static IReadOnlyList<LogicalSizePreset> StandardPresets { get; } = new[]
        {
            LogicalSizePreset.Size100MB,
            LogicalSizePreset.Size1GB,
            LogicalSizePreset.Size5GB,
            LogicalSizePreset.Size10GB,
            LogicalSizePreset.Size25GB,
            LogicalSizePreset.Size50GB,
            LogicalSizePreset.Size100GB,
            LogicalSizePreset.Size250GB,
            LogicalSizePreset.Size500GB,
            LogicalSizePreset.Size1TB
        };

        public static long ToBytes(this LogicalSizePreset preset) => preset switch
        {
            LogicalSizePreset.Size100MB => 100L * MiB,
            LogicalSizePreset.Size1GB => 1L * GiB,
            LogicalSizePreset.Size5GB => 5L * GiB,
            LogicalSizePreset.Size10GB => 10L * GiB,
            LogicalSizePreset.Size25GB => 25L * GiB,
            LogicalSizePreset.Size50GB => 50L * GiB,
            LogicalSizePreset.Size100GB => 100L * GiB,
            LogicalSizePreset.Size250GB => 250L * GiB,
            LogicalSizePreset.Size500GB => 500L * GiB,
            LogicalSizePreset.Size1TB => 1L * TiB,
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported logical size preset.")
        };

        public static bool TryParseSizeString(string? raw, out long bytes)
        {
            bytes = 0L;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string trimmed = raw.Trim();
            int split = 0;
            while (split < trimmed.Length && (char.IsAsciiDigit(trimmed[split]) || trimmed[split] == '.' || trimmed[split] == '_'))
            {
                split++;
            }

            if (split == 0)
            {
                return false;
            }

            string numberText = trimmed[..split].Replace("_", string.Empty, StringComparison.Ordinal);
            string unitText = trimmed[split..].Trim().ToUpperInvariant();

            if (!decimal.TryParse(numberText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value) || value < 0m)
            {
                return false;
            }

            decimal multiplier = unitText switch
            {
                "" or "B" => 1m,
                "K" or "KB" or "KIB" => KiB,
                "M" or "MB" or "MIB" => MiB,
                "G" or "GB" or "GIB" => GiB,
                "T" or "TB" or "TIB" => TiB,
                _ => -1m
            };

            if (multiplier <= 0m)
            {
                return false;
            }

            decimal scaled = decimal.Truncate(value * multiplier);
            if (scaled > long.MaxValue)
            {
                return false;
            }

            bytes = (long)scaled;
            return true;
        }

        public static string FormatLogicalSize(long bytes)
        {
            if (bytes >= TiB)
            {
                return $"{bytes / (double)TiB:0.##} TiB";
            }

            if (bytes >= GiB)
            {
                return $"{bytes / (double)GiB:0.##} GiB";
            }

            if (bytes >= MiB)
            {
                return $"{bytes / (double)MiB:0.##} MiB";
            }

            if (bytes >= KiB)
            {
                return $"{bytes / (double)KiB:0.##} KiB";
            }

            return $"{bytes} B";
        }
    }

    public enum BenchmarkExecutionKind
    {
        AddressingCapacity,
        SparseFiles,
        MaterializedThroughput
    }

    public enum SyntheticAssetKind
    {
        Texture2D,
        Texture2DArray,
        Cubemap,
        Sprite,
        SpriteAtlas,
        Mesh,
        SkinnedMesh,
        GameObject,
        Transform,
        Material,
        Shader,
        ComputeShader,
        AnimationClip,
        Animator,
        AudioClip,
        VideoClip,
        TextAsset,
        MonoBehaviour,
        ScriptableObject,
        TerrainData,
        ParticleSystem,
        Font,
        Live2D
    }

    public static class SyntheticAssetKinds
    {
        public static IReadOnlyList<SyntheticAssetKind> All { get; } = new[]
        {
            SyntheticAssetKind.Texture2D,
            SyntheticAssetKind.Texture2DArray,
            SyntheticAssetKind.Cubemap,
            SyntheticAssetKind.Sprite,
            SyntheticAssetKind.SpriteAtlas,
            SyntheticAssetKind.Mesh,
            SyntheticAssetKind.SkinnedMesh,
            SyntheticAssetKind.GameObject,
            SyntheticAssetKind.Transform,
            SyntheticAssetKind.Material,
            SyntheticAssetKind.Shader,
            SyntheticAssetKind.ComputeShader,
            SyntheticAssetKind.AnimationClip,
            SyntheticAssetKind.Animator,
            SyntheticAssetKind.AudioClip,
            SyntheticAssetKind.VideoClip,
            SyntheticAssetKind.TextAsset,
            SyntheticAssetKind.MonoBehaviour,
            SyntheticAssetKind.ScriptableObject,
            SyntheticAssetKind.TerrainData,
            SyntheticAssetKind.ParticleSystem,
            SyntheticAssetKind.Font,
            SyntheticAssetKind.Live2D
        };

        public static ClassIDType ToClassIdType(this SyntheticAssetKind kind) => kind switch
        {
            SyntheticAssetKind.Texture2D => ClassIDType.Texture2D,
            SyntheticAssetKind.Texture2DArray => ClassIDType.Texture2DArray,
            SyntheticAssetKind.Cubemap => ClassIDType.Cubemap,
            SyntheticAssetKind.Sprite => ClassIDType.Sprite,
            SyntheticAssetKind.SpriteAtlas => ClassIDType.SpriteAtlas,
            SyntheticAssetKind.Mesh => ClassIDType.Mesh,
            SyntheticAssetKind.SkinnedMesh => ClassIDType.SkinnedMeshRenderer,
            SyntheticAssetKind.GameObject => ClassIDType.GameObject,
            SyntheticAssetKind.Transform => ClassIDType.Transform,
            SyntheticAssetKind.Material => ClassIDType.Material,
            SyntheticAssetKind.Shader => ClassIDType.Shader,
            SyntheticAssetKind.ComputeShader => ClassIDType.ComputeShader,
            SyntheticAssetKind.AnimationClip => ClassIDType.AnimationClip,
            SyntheticAssetKind.Animator => ClassIDType.Animator,
            SyntheticAssetKind.AudioClip => ClassIDType.AudioClip,
            SyntheticAssetKind.VideoClip => ClassIDType.VideoClip,
            SyntheticAssetKind.TextAsset => ClassIDType.TextAsset,
            SyntheticAssetKind.MonoBehaviour => ClassIDType.MonoBehaviour,
            SyntheticAssetKind.ScriptableObject => ClassIDType.MonoBehaviour,
            SyntheticAssetKind.TerrainData => ClassIDType.TerrainData,
            SyntheticAssetKind.ParticleSystem => ClassIDType.ParticleSystem,
            SyntheticAssetKind.Font => ClassIDType.Font,
            SyntheticAssetKind.Live2D => ClassIDType.TextAsset,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported synthetic asset kind.")
        };
    }

    public enum ReferenceGraphTopology
    {
        DeepChains,
        CircularDependencies,
        SharedDependencies,
        OrphanObjects,
        BrokenReferences,
        ExternalReferences,
        DenseGraphs,
        SparseGraphs,
        MillionsOfRelations,
        HighlyReusedSubgraphs
    }

    public enum BenchmarkProfileKind
    {
        Smoke,
        Small,
        Medium,
        Large,
        Extreme,
        Stress,
        Endurance
    }

    public enum ScenarioRunStatus
    {
        Passed,
        Failed,
        NotExecutedInsufficientCapacity
    }

    public sealed class AssetTypeDistributionProfile
    {
        private readonly Dictionary<SyntheticAssetKind, double> _weights;
        private readonly SyntheticAssetKind[] _orderedKinds;
        private readonly double[] _cumulativeWeights;
        private readonly double _totalWeight;

        public string Name { get; }
        public IReadOnlyDictionary<SyntheticAssetKind, double> Weights => _weights;
        public IReadOnlyList<SyntheticAssetKind> ActiveKinds => _orderedKinds;

        public AssetTypeDistributionProfile(string name, IReadOnlyDictionary<SyntheticAssetKind, double> weights)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(weights);

            _weights = new Dictionary<SyntheticAssetKind, double>();
            var kinds = new List<SyntheticAssetKind>(weights.Count);
            var cumulative = new List<double>(weights.Count);
            double runningTotal = 0.0;

            foreach (var kind in SyntheticAssetKinds.All)
            {
                if (!weights.TryGetValue(kind, out double weight))
                {
                    continue;
                }

                if (!double.IsFinite(weight) || weight < 0.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(weights), weight, $"Weight for {kind} must be finite and non-negative.");
                }

                _weights[kind] = weight;
                if (weight > 0.0)
                {
                    runningTotal += weight;
                    kinds.Add(kind);
                    cumulative.Add(runningTotal);
                }
            }

            if (kinds.Count == 0 || runningTotal <= 0.0 || !double.IsFinite(runningTotal))
            {
                throw new ArgumentException("Asset type distribution must contain at least one positive finite weight.", nameof(weights));
            }

            Name = name;
            _orderedKinds = kinds.ToArray();
            _cumulativeWeights = cumulative.ToArray();
            _totalWeight = runningTotal;
        }

        public static AssetTypeDistributionProfile CreateBalancedDefault()
        {
            var weights = new Dictionary<SyntheticAssetKind, double>
            {
                [SyntheticAssetKind.Texture2D] = 16.0,
                [SyntheticAssetKind.Texture2DArray] = 1.5,
                [SyntheticAssetKind.Cubemap] = 1.5,
                [SyntheticAssetKind.Sprite] = 9.0,
                [SyntheticAssetKind.SpriteAtlas] = 1.5,
                [SyntheticAssetKind.Mesh] = 8.0,
                [SyntheticAssetKind.SkinnedMesh] = 3.0,
                [SyntheticAssetKind.GameObject] = 12.0,
                [SyntheticAssetKind.Transform] = 12.0,
                [SyntheticAssetKind.Material] = 7.0,
                [SyntheticAssetKind.Shader] = 2.0,
                [SyntheticAssetKind.ComputeShader] = 1.0,
                [SyntheticAssetKind.AnimationClip] = 4.0,
                [SyntheticAssetKind.Animator] = 1.5,
                [SyntheticAssetKind.AudioClip] = 4.0,
                [SyntheticAssetKind.VideoClip] = 0.8,
                [SyntheticAssetKind.TextAsset] = 4.0,
                [SyntheticAssetKind.MonoBehaviour] = 4.5,
                [SyntheticAssetKind.ScriptableObject] = 3.5,
                [SyntheticAssetKind.TerrainData] = 0.7,
                [SyntheticAssetKind.ParticleSystem] = 1.5,
                [SyntheticAssetKind.Font] = 0.5,
                [SyntheticAssetKind.Live2D] = 0.5
            };
            return new AssetTypeDistributionProfile("BalancedAll23", weights);
        }

        public static AssetTypeDistributionProfile CreateUniformAll23()
        {
            var weights = new Dictionary<SyntheticAssetKind, double>(SyntheticAssetKinds.All.Count);
            foreach (var kind in SyntheticAssetKinds.All)
            {
                weights[kind] = 1.0;
            }
            return new AssetTypeDistributionProfile("UniformAll23", weights);
        }

        public SyntheticAssetKind Sample(ref DeterministicPrng rng)
        {
            double target = rng.NextDouble() * _totalWeight;
            int idx = Array.BinarySearch(_cumulativeWeights, target);
            if (idx < 0)
            {
                idx = ~idx;
            }

            if (idx >= _orderedKinds.Length)
            {
                idx = _orderedKinds.Length - 1;
            }

            return _orderedKinds[idx];
        }

        public SyntheticAssetKind SampleCyclic(long index)
        {
            int count = _orderedKinds.Length;
            long normalized = index % count;
            if (normalized < 0)
            {
                normalized += count;
            }

            return _orderedKinds[(int)normalized];
        }
    }

    public sealed class LargeScaleDatasetOptions
    {
        public long AssetCount { get; init; } = (long)AssetCountPreset.Count1K;
        public PhysicalLayoutScenario Layout { get; init; } = PhysicalLayoutScenario.FewFilesManyObjects;
        public long LogicalSizeBytes { get; init; } = LogicalSizePreset.Size100MB.ToBytes();
        public BenchmarkExecutionKind ExecutionKind { get; init; } = BenchmarkExecutionKind.MaterializedThroughput;
        public ulong Seed { get; init; } = 0x51A7_E5ED_0001_2026UL;
        public AssetTypeDistributionProfile Distribution { get; init; } = AssetTypeDistributionProfile.CreateBalancedDefault();
        public int FileCountHint { get; init; } = 4;
        public int NestingDepth { get; init; } = 8;
        public int SplitPartCount { get; init; } = 4;
        public int PayloadBytesPerAsset { get; init; }
        public string UnityVersion { get; init; } = "2022.3.20f1";
        public bool UseSparseFiles { get; init; }
        public UnityFsCompressionMode BundleCompression { get; init; } = UnityFsCompressionMode.None;
    }

    public sealed class LargeScaleProfileConfig
    {
        public BenchmarkProfileKind Profile { get; init; } = BenchmarkProfileKind.Smoke;
        public IReadOnlyList<long> AssetCountTiers { get; init; } = new[] { (long)AssetCountPreset.Count1K };
        public IReadOnlyList<PhysicalLayoutScenario> PhysicalLayouts { get; init; } = new[] { PhysicalLayoutScenario.FewFilesManyObjects };
        public IReadOnlyList<long> LogicalSizeTiersBytes { get; init; } = new[] { LogicalSizePreset.Size100MB.ToBytes() };
        public IReadOnlyList<ReferenceGraphTopology> GraphTopologies { get; init; } = new[] { ReferenceGraphTopology.SparseGraphs };
        public BenchmarkExecutionKind StorageMode { get; init; } = BenchmarkExecutionKind.MaterializedThroughput;
        public int WarmupIterations { get; init; } = 1;
        public int MeasuredIterations { get; init; } = 3;
        public int EnduranceDurationSeconds { get; init; }
        public string OutputDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "assetstudio-large-scale-benchmarks");
        public ulong Seed { get; init; } = 0x51A7_E5ED_0001_2026UL;
        public double MaxRamFraction { get; init; } = 0.55;
        public double MaxDiskFraction { get; init; } = 0.70;

        public static LargeScaleProfileConfig FromProfileAndEnvironment(
            BenchmarkProfileKind profile,
            Func<string, string?>? getEnv = null)
        {
            getEnv ??= Environment.GetEnvironmentVariable;

            string? profileEnv = getEnv("ASSETSTUDIO_SCALE_PROFILE");
            if (!string.IsNullOrWhiteSpace(profileEnv) &&
                Enum.TryParse<BenchmarkProfileKind>(profileEnv.Trim(), ignoreCase: true, out var parsedProfile))
            {
                profile = parsedProfile;
            }

            var defaults = CreateDefaults(profile);

            IReadOnlyList<long> assetCounts = defaults.AssetCountTiers;
            string? assetCountEnv = getEnv("ASSETSTUDIO_SCALE_ASSET_COUNT");
            if (!string.IsNullOrWhiteSpace(assetCountEnv) &&
                long.TryParse(assetCountEnv.Trim().Replace("_", string.Empty, StringComparison.Ordinal), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedAssetCount) &&
                parsedAssetCount > 0)
            {
                assetCounts = new[] { parsedAssetCount };
            }

            IReadOnlyList<long> logicalSizes = defaults.LogicalSizeTiersBytes;
            string? logicalSizeEnv = getEnv("ASSETSTUDIO_SCALE_LOGICAL_SIZE");
            if (!string.IsNullOrWhiteSpace(logicalSizeEnv) &&
                LogicalSizePresets.TryParseSizeString(logicalSizeEnv, out long parsedSizeBytes) &&
                parsedSizeBytes > 0)
            {
                logicalSizes = new[] { parsedSizeBytes };
            }

            IReadOnlyList<PhysicalLayoutScenario> layouts = defaults.PhysicalLayouts;
            string? layoutEnv = getEnv("ASSETSTUDIO_SCALE_LAYOUT");
            if (!string.IsNullOrWhiteSpace(layoutEnv) &&
                Enum.TryParse<PhysicalLayoutScenario>(layoutEnv.Trim(), ignoreCase: true, out var parsedLayout))
            {
                layouts = new[] { parsedLayout };
            }

            BenchmarkExecutionKind storageMode = defaults.StorageMode;
            string? storageModeEnv = getEnv("ASSETSTUDIO_SCALE_STORAGE_MODE");
            if (!string.IsNullOrWhiteSpace(storageModeEnv) &&
                Enum.TryParse<BenchmarkExecutionKind>(storageModeEnv.Trim(), ignoreCase: true, out var parsedStorageMode))
            {
                storageMode = parsedStorageMode;
            }

            ulong seed = defaults.Seed;
            string? seedEnv = getEnv("ASSETSTUDIO_SCALE_SEED");
            if (!string.IsNullOrWhiteSpace(seedEnv) && TryParseSeed(seedEnv, out ulong parsedSeed))
            {
                seed = parsedSeed;
            }

            string outputDir = defaults.OutputDirectory;
            string? scaleOutEnv = getEnv("ASSETSTUDIO_SCALE_OUTPUT_DIR");
            string? benchOutEnv = getEnv("ASSETSTUDIO_BENCHMARK_OUTPUT_DIR");
            if (!string.IsNullOrWhiteSpace(scaleOutEnv))
            {
                outputDir = Path.GetFullPath(scaleOutEnv.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(benchOutEnv))
            {
                outputDir = Path.GetFullPath(benchOutEnv.Trim());
            }

            int enduranceSeconds = defaults.EnduranceDurationSeconds;
            string? enduranceEnv = getEnv("ASSETSTUDIO_SCALE_ENDURANCE_SECONDS");
            if (!string.IsNullOrWhiteSpace(enduranceEnv) &&
                int.TryParse(enduranceEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedEndurance) &&
                parsedEndurance >= 0)
            {
                enduranceSeconds = parsedEndurance;
            }

            int warmup = defaults.WarmupIterations;
            string? warmupEnv = getEnv("ASSETSTUDIO_BENCHMARK_WARMUP");
            if (!string.IsNullOrWhiteSpace(warmupEnv) &&
                int.TryParse(warmupEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedWarmup) &&
                parsedWarmup >= 0)
            {
                warmup = parsedWarmup;
            }

            int iterations = defaults.MeasuredIterations;
            string? iterationsEnv = getEnv("ASSETSTUDIO_BENCHMARK_ITERATIONS");
            if (!string.IsNullOrWhiteSpace(iterationsEnv) &&
                int.TryParse(iterationsEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedIterations) &&
                parsedIterations > 0)
            {
                iterations = parsedIterations;
            }

            return new LargeScaleProfileConfig
            {
                Profile = profile,
                AssetCountTiers = assetCounts,
                PhysicalLayouts = layouts,
                LogicalSizeTiersBytes = logicalSizes,
                GraphTopologies = defaults.GraphTopologies,
                StorageMode = storageMode,
                WarmupIterations = warmup,
                MeasuredIterations = iterations,
                EnduranceDurationSeconds = enduranceSeconds,
                OutputDirectory = outputDir,
                Seed = seed,
                MaxRamFraction = defaults.MaxRamFraction,
                MaxDiskFraction = defaults.MaxDiskFraction
            };
        }

        private static LargeScaleProfileConfig CreateDefaults(BenchmarkProfileKind profile)
        {
            var allLayouts = Enum.GetValues<PhysicalLayoutScenario>();
            var allTopologies = Enum.GetValues<ReferenceGraphTopology>();

            return profile switch
            {
                BenchmarkProfileKind.Smoke => new LargeScaleProfileConfig
                {
                    Profile = profile,
                    AssetCountTiers = new[] { (long)AssetCountPreset.Count1K },
                    PhysicalLayouts = new[] { PhysicalLayoutScenario.FewFilesManyObjects },
                    LogicalSizeTiersBytes = new[] { LogicalSizePreset.Size100MB.ToBytes() },
                    GraphTopologies = new[] { ReferenceGraphTopology.SharedDependencies },
                    StorageMode = BenchmarkExecutionKind.SparseFiles,
                    WarmupIterations = 1,
                    MeasuredIterations = 1,
                    EnduranceDurationSeconds = 0
                },
                BenchmarkProfileKind.Small => new LargeScaleProfileConfig
                {
                    Profile = profile,
                    AssetCountTiers = new[] { (long)AssetCountPreset.Count1K, (long)AssetCountPreset.Count10K },
                    PhysicalLayouts = new[]
                    {
                        PhysicalLayoutScenario.FewFilesManyObjects,
                        PhysicalLayoutScenario.ManyFilesFewObjects,
                        PhysicalLayoutScenario.ResSAndResourceFiles,
                        PhysicalLayoutScenario.SplitNFiles
                    },
                    LogicalSizeTiersBytes = new[] { LogicalSizePreset.Size100MB.ToBytes(), LogicalSizePreset.Size1GB.ToBytes() },
                    GraphTopologies = new[]
                    {
                        ReferenceGraphTopology.DeepChains,
                        ReferenceGraphTopology.CircularDependencies,
                        ReferenceGraphTopology.SharedDependencies
                    },
                    StorageMode = BenchmarkExecutionKind.MaterializedThroughput,
                    WarmupIterations = 1,
                    MeasuredIterations = 3
                },
                BenchmarkProfileKind.Medium => new LargeScaleProfileConfig
                {
                    Profile = profile,
                    AssetCountTiers = new[]
                    {
                        (long)AssetCountPreset.Count10K,
                        (long)AssetCountPreset.Count50K,
                        (long)AssetCountPreset.Count100K
                    },
                    PhysicalLayouts = allLayouts,
                    LogicalSizeTiersBytes = new[]
                    {
                        LogicalSizePreset.Size100MB.ToBytes(),
                        LogicalSizePreset.Size1GB.ToBytes(),
                        LogicalSizePreset.Size5GB.ToBytes(),
                        LogicalSizePreset.Size10GB.ToBytes()
                    },
                    GraphTopologies = allTopologies,
                    StorageMode = BenchmarkExecutionKind.SparseFiles,
                    WarmupIterations = 1,
                    MeasuredIterations = 3
                },
                BenchmarkProfileKind.Large => new LargeScaleProfileConfig
                {
                    Profile = profile,
                    AssetCountTiers = new[]
                    {
                        (long)AssetCountPreset.Count100K,
                        (long)AssetCountPreset.Count250K,
                        (long)AssetCountPreset.Count500K,
                        (long)AssetCountPreset.Count1M
                    },
                    PhysicalLayouts = allLayouts,
                    LogicalSizeTiersBytes = new[]
                    {
                        LogicalSizePreset.Size10GB.ToBytes(),
                        LogicalSizePreset.Size25GB.ToBytes(),
                        LogicalSizePreset.Size50GB.ToBytes(),
                        LogicalSizePreset.Size100GB.ToBytes()
                    },
                    GraphTopologies = allTopologies,
                    StorageMode = BenchmarkExecutionKind.SparseFiles,
                    WarmupIterations = 1,
                    MeasuredIterations = 2
                },
                BenchmarkProfileKind.Extreme => new LargeScaleProfileConfig
                {
                    Profile = profile,
                    AssetCountTiers = new[]
                    {
                        (long)AssetCountPreset.Count1M,
                        (long)AssetCountPreset.Count2M,
                        (long)AssetCountPreset.Count5M,
                        (long)AssetCountPreset.Count10M
                    },
                    PhysicalLayouts = allLayouts,
                    LogicalSizeTiersBytes = new[]
                    {
                        LogicalSizePreset.Size100GB.ToBytes(),
                        LogicalSizePreset.Size250GB.ToBytes(),
                        LogicalSizePreset.Size500GB.ToBytes(),
                        LogicalSizePreset.Size1TB.ToBytes()
                    },
                    GraphTopologies = allTopologies,
                    StorageMode = BenchmarkExecutionKind.AddressingCapacity,
                    WarmupIterations = 0,
                    MeasuredIterations = 1
                },
                BenchmarkProfileKind.Stress => new LargeScaleProfileConfig
                {
                    Profile = profile,
                    AssetCountTiers = AssetCountPresets.StandardAssetCounts,
                    PhysicalLayouts = allLayouts,
                    LogicalSizeTiersBytes = new[]
                    {
                        LogicalSizePreset.Size1GB.ToBytes(),
                        LogicalSizePreset.Size10GB.ToBytes(),
                        LogicalSizePreset.Size100GB.ToBytes(),
                        LogicalSizePreset.Size1TB.ToBytes()
                    },
                    GraphTopologies = allTopologies,
                    StorageMode = BenchmarkExecutionKind.SparseFiles,
                    WarmupIterations = 1,
                    MeasuredIterations = 2
                },
                BenchmarkProfileKind.Endurance => new LargeScaleProfileConfig
                {
                    Profile = profile,
                    AssetCountTiers = new[]
                    {
                        (long)AssetCountPreset.Count50K,
                        (long)AssetCountPreset.Count100K,
                        (long)AssetCountPreset.Count250K
                    },
                    PhysicalLayouts = new[]
                    {
                        PhysicalLayoutScenario.FewFilesManyObjects,
                        PhysicalLayoutScenario.ThousandsOfSmallBundles,
                        PhysicalLayoutScenario.MultiFolderDistributed,
                        PhysicalLayoutScenario.ResSAndResourceFiles
                    },
                    LogicalSizeTiersBytes = new[] { LogicalSizePreset.Size1GB.ToBytes(), LogicalSizePreset.Size10GB.ToBytes() },
                    GraphTopologies = new[]
                    {
                        ReferenceGraphTopology.SharedDependencies,
                        ReferenceGraphTopology.CircularDependencies,
                        ReferenceGraphTopology.HighlyReusedSubgraphs
                    },
                    StorageMode = BenchmarkExecutionKind.SparseFiles,
                    WarmupIterations = 1,
                    MeasuredIterations = 5,
                    EnduranceDurationSeconds = 300
                },
                _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Unsupported benchmark profile kind.")
            };
        }

        private static bool TryParseSeed(string raw, out ulong seed)
        {
            string trimmed = raw.Trim().Replace("_", string.Empty, StringComparison.Ordinal);
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(trimmed[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out seed);
            }

            return ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed);
        }
    }

    public sealed record SparseCapabilityReport(
        bool Supported,
        long LogicalProbeBytes,
        long PhysicalAllocatedBytes,
        string FileSystemDetails,
        string? Reason);

    public sealed record CapacityRequirement(
        long RequiredPhysicalDiskBytes,
        long RequiredLogicalDiskBytes,
        long RequiredRamBytes,
        bool RequiresSparseFiles,
        bool Requires64BitProcess);

    public sealed record CapacityCheckResult(
        bool CanExecute,
        long AvailableDiskBytes,
        long AvailableRamBytes,
        long TotalRamBytes,
        bool Is64BitProcess,
        SparseCapabilityReport SparseCapability,
        CapacityRequirement Requirement,
        string? UnavailableReason);

    public sealed class LargeScaleScenarioReportEntry
    {
        public string ScenarioId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public BenchmarkExecutionKind ExecutionKind { get; set; }
        public ScenarioRunStatus Status { get; set; }
        public PhysicalLayoutScenario? Layout { get; set; }
        public ReferenceGraphTopology? Topology { get; set; }
        public long AssetCount { get; set; }
        public long FileCount { get; set; }
        public long LogicalSizeBytes { get; set; }
        public long PhysicalDiskBytes { get; set; }
        public StatisticalSummary? ElapsedMs { get; set; }
        public double? AssetsPerSecond { get; set; }
        public double? MegabytesPerSecond { get; set; }
        public long PeakWorkingSetBytes { get; set; }
        public long PeakPrivateBytes { get; set; }
        public long PeakManagedHeapBytes { get; set; }
        public long TotalAllocatedBytes { get; set; }
        public int Gen0Delta { get; set; }
        public int Gen1Delta { get; set; }
        public int Gen2Delta { get; set; }
        public double GcPauseDeltaMs { get; set; }
        public long LockContentionDelta { get; set; }
        public long IoReadBytesDelta { get; set; }
        public long IoWriteBytesDelta { get; set; }
        public long VerifiedAssetCount { get; set; }
        public bool IntegrityPassed { get; set; }
        public string IntegrityDetails { get; set; } = string.Empty;
        public string? UnavailableReason { get; set; }
        public Dictionary<string, object?> ExtraMetrics { get; set; } = new(StringComparer.Ordinal);
    }

    public sealed class LargeScaleBenchmarkReport
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter() }
        };

        public int SchemaVersion { get; init; } = 1;
        public string TimestampUtc { get; set; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        public string CommitHash { get; set; } = string.Empty;
        public string BuildConfiguration { get; set; } = string.Empty;
        public string DotNetRuntime { get; set; } = string.Empty;
        public string OperatingSystem { get; set; } = string.Empty;
        public string Architecture { get; set; } = string.Empty;
        public string CpuModel { get; set; } = string.Empty;
        public int LogicalProcessors { get; set; }
        public HostMemoryInfo HostMemory { get; set; } = new(0, 0);
        public BenchmarkProfileKind Profile { get; set; }
        public ulong Seed { get; set; }
        public List<LargeScaleScenarioReportEntry> Entries { get; set; } = new();
        public bool AllExecutedScenariosPassed => Entries.All(static e => e.Status != ScenarioRunStatus.Failed);

        public static LargeScaleBenchmarkReport CreateForCurrentHost(BenchmarkProfileKind profile, ulong seed)
        {
            var env = PerformanceBaselineTelemetry.CaptureBenchmarkEnvironmentInfo();
            var hostMem = PerformanceBaselineTelemetry.CaptureHostMemory();

            return new LargeScaleBenchmarkReport
            {
                TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                CommitHash = string.IsNullOrWhiteSpace(env.CommitHash)
                    ? PerformanceBaselineTelemetry.GetGitCommitHash()
                    : env.CommitHash,
                BuildConfiguration = PerformanceBaselineTelemetry.GetBuildConfiguration(),
                DotNetRuntime = env.DotNetRuntime,
                OperatingSystem = env.OperatingSystem,
                Architecture = env.Architecture,
                CpuModel = PerformanceBaselineTelemetry.GetCpuModelName(),
                LogicalProcessors = env.ProcessorCount,
                HostMemory = hostMem,
                Profile = profile,
                Seed = seed
            };
        }

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public void WriteJson(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, ToJson(), Utf8NoBom);
        }

        public string ToMarkdown()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Large-Scale Synthetic Benchmark Report");
            sb.AppendLine();
            sb.AppendLine($"- Timestamp (UTC): `{TimestampUtc}`");
            sb.AppendLine($"- Profile: `{Profile}`");
            sb.AppendLine($"- Seed: `0x{Seed:X16}`");
            sb.AppendLine($"- Commit: `{CommitHash}` ({BuildConfiguration})");
            sb.AppendLine($"- Runtime: `{DotNetRuntime}` ({OperatingSystem} / {Architecture})");
            sb.AppendLine($"- CPU: `{CpuModel}` ({LogicalProcessors} logical processors)");
            sb.AppendLine($"- Host RAM: {LogicalSizePresets.FormatLogicalSize(HostMemory.AvailablePhysicalBytes)} available / {LogicalSizePresets.FormatLogicalSize(HostMemory.TotalPhysicalBytes)} total");
            sb.AppendLine();

            AppendExecutionKindSection(sb, "Addressing Capacity Scenarios", BenchmarkExecutionKind.AddressingCapacity);
            AppendExecutionKindSection(sb, "Sparse File Scenarios", BenchmarkExecutionKind.SparseFiles);
            AppendExecutionKindSection(sb, "Materialized Throughput Scenarios", BenchmarkExecutionKind.MaterializedThroughput);
            AppendInsufficientCapacitySection(sb);

            return sb.ToString();
        }

        public void WriteMarkdown(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, ToMarkdown(), Utf8NoBom);
        }

        private void AppendExecutionKindSection(StringBuilder sb, string heading, BenchmarkExecutionKind kind)
        {
            var executed = new List<LargeScaleScenarioReportEntry>();
            foreach (var entry in Entries)
            {
                if (entry.ExecutionKind == kind && entry.Status != ScenarioRunStatus.NotExecutedInsufficientCapacity)
                {
                    executed.Add(entry);
                }
            }

            sb.AppendLine($"## {heading}");
            sb.AppendLine();
            if (executed.Count == 0)
            {
                sb.AppendLine("_No scenarios executed in this category._");
                sb.AppendLine();
                return;
            }

            sb.AppendLine("| Scenario | Status | Layout | Topology | Assets | Files | Logical Size | Physical Disk | Median (ms) | P95 (ms) | Assets/s | MiB/s | Peak WS | Managed Peak | GC (0/1/2) | Integrity |");
            sb.AppendLine("| --- | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |");

            foreach (var e in executed)
            {
                string median = e.ElapsedMs is { Iterations: > 0 } ? e.ElapsedMs.Median.ToString("0.###", CultureInfo.InvariantCulture) : "-";
                string p95 = e.ElapsedMs is { Iterations: > 0 } ? e.ElapsedMs.P95.ToString("0.###", CultureInfo.InvariantCulture) : "-";
                string aps = e.AssetsPerSecond.HasValue ? e.AssetsPerSecond.Value.ToString("0.#", CultureInfo.InvariantCulture) : "-";
                string mbps = e.MegabytesPerSecond.HasValue ? e.MegabytesPerSecond.Value.ToString("0.##", CultureInfo.InvariantCulture) : "-";
                string layout = e.Layout?.ToString() ?? "-";
                string topology = e.Topology?.ToString() ?? "-";
                string gc = $"{e.Gen0Delta}/{e.Gen1Delta}/{e.Gen2Delta}";
                string integrity = e.IntegrityPassed ? "PASS" : $"FAIL ({EscapeCell(e.IntegrityDetails)})";

                sb.AppendLine(
                    $"| `{EscapeCell(e.ScenarioId)}` | `{e.Status}` | `{layout}` | `{topology}` | {e.AssetCount:N0} | {e.FileCount:N0} | {LogicalSizePresets.FormatLogicalSize(e.LogicalSizeBytes)} | {LogicalSizePresets.FormatLogicalSize(e.PhysicalDiskBytes)} | {median} | {p95} | {aps} | {mbps} | {LogicalSizePresets.FormatLogicalSize(e.PeakWorkingSetBytes)} | {LogicalSizePresets.FormatLogicalSize(e.PeakManagedHeapBytes)} | {gc} | {integrity} |");
            }

            sb.AppendLine();
        }

        private void AppendInsufficientCapacitySection(StringBuilder sb)
        {
            var skipped = new List<LargeScaleScenarioReportEntry>();
            foreach (var entry in Entries)
            {
                if (entry.Status == ScenarioRunStatus.NotExecutedInsufficientCapacity)
                {
                    skipped.Add(entry);
                }
            }

            sb.AppendLine("## Scenarios Not Executed (Insufficient Capacity)");
            sb.AppendLine();
            if (skipped.Count == 0)
            {
                sb.AppendLine("_All requested scenarios met host capacity requirements._");
                sb.AppendLine();
                return;
            }

            sb.AppendLine("| Scenario | Execution Kind | Layout | Assets | Logical Size | Reason |");
            sb.AppendLine("| --- | --- | --- | ---: | ---: | --- |");
            foreach (var e in skipped)
            {
                string layout = e.Layout?.ToString() ?? "-";
                string reason = string.IsNullOrWhiteSpace(e.UnavailableReason) ? "Insufficient host capacity." : e.UnavailableReason;
                sb.AppendLine(
                    $"| `{EscapeCell(e.ScenarioId)}` | `{e.ExecutionKind}` | `{layout}` | {e.AssetCount:N0} | {LogicalSizePresets.FormatLogicalSize(e.LogicalSizeBytes)} | {EscapeCell(reason)} |");
            }

            sb.AppendLine();
        }

        private static string EscapeCell(string value) =>
            value.Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal);
    }
}
