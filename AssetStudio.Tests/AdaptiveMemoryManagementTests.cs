#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Security;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests;

public class AdaptiveMemoryManagementTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset? initialUtc = null)
        {
            _utcNow = initialUtc ?? new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(delta), delta, "Time cannot move backward.");
            }

            _utcNow = _utcNow.Add(delta);
        }
    }

    private sealed class FakeSystemMemorySensor : ISystemMemorySensor
    {
        private readonly TimeProvider _timeProvider;

        public FakeSystemMemorySensor(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public long TotalPhysicalMemoryBytes { get; set; } = 32L * GiB;
        public long AvailablePhysicalMemoryBytes { get; set; } = 24L * GiB;
        public long EffectiveProcessMemoryLimitBytes { get; set; } = 32L * GiB;
        public long? ContainerMemoryLimitBytes { get; set; }
        public long? ContainerMemoryUsageBytes { get; set; }
        public bool IsContainerLimitActive { get; set; }
        public double SystemMemoryLoadPercent { get; set; } = 25.0;
        public long ProcessWorkingSetBytes { get; set; } = 256L * MiB;
        public long OtherApplicationsMemoryBytes { get; set; } = 4L * GiB;
        public long? AvailableTempDiskBytes { get; set; } = 10L * GiB;
        public long? GpuBudgetBytes { get; set; } = 8L * GiB;
        public long? GpuUsageBytes { get; set; } = 512L * MiB;

        public int CaptureCalls { get; private set; }
        public int LastActiveProjectCount { get; private set; }
        public int LastConcurrentOperationCount { get; private set; }
        public string? LastTempSpillDirectory { get; private set; }

        public SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null)
        {
            CaptureCalls++;
            LastActiveProjectCount = activeProjectCount;
            LastConcurrentOperationCount = concurrentOperationCount;
            LastTempSpillDirectory = tempSpillDirectory;

            return new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: TotalPhysicalMemoryBytes,
                AvailablePhysicalMemoryBytes: AvailablePhysicalMemoryBytes,
                EffectiveProcessMemoryLimitBytes: EffectiveProcessMemoryLimitBytes,
                ContainerMemoryLimitBytes: ContainerMemoryLimitBytes,
                ContainerMemoryUsageBytes: ContainerMemoryUsageBytes,
                IsContainerLimitActive: IsContainerLimitActive,
                SystemMemoryLoadPercent: SystemMemoryLoadPercent,
                ProcessWorkingSetBytes: ProcessWorkingSetBytes,
                OtherApplicationsMemoryBytes: OtherApplicationsMemoryBytes,
                AvailableTempDiskBytes: AvailableTempDiskBytes,
                GpuBudgetBytes: GpuBudgetBytes,
                GpuUsageBytes: GpuUsageBytes,
                ActiveProjectCount: activeProjectCount,
                ConcurrentOperationCount: concurrentOperationCount,
                CapturedUtc: _timeProvider.GetUtcNow());
        }
    }

    private sealed class RecordingRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly Func<MemoryRecoveryContext, MemoryRecoveryResult>? _handler;

        public RecordingRecoveryParticipant(
            string name,
            MemoryBudgetCategory category,
            ResourcePriority priority,
            MemoryRecoveryAction supportedActions,
            Func<MemoryRecoveryContext, MemoryRecoveryResult>? handler = null)
        {
            Name = name;
            Category = category;
            Priority = priority;
            SupportedActions = supportedActions;
            _handler = handler;
        }

        public string Name { get; }
        public MemoryBudgetCategory Category { get; }
        public ResourcePriority Priority { get; }
        public MemoryRecoveryAction SupportedActions { get; }
        public List<MemoryRecoveryContext> Invocations { get; } = new();

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            Invocations.Add(context);
            return _handler != null
                ? _handler(context)
                : new MemoryRecoveryResult(ReclaimedBytes: 0, ItemsEvicted: 0, SkippedPinnedItems: 0, SpilledToDisk: false);
        }
    }

    [Fact]
    public void CoordinatedCategories_AliasesAndLegacyPolicyDefaults_RemainConsistentWithoutDoubleCounting()
    {
        Assert.Equal(MemoryBudgetCategory.Decompression, MemoryBudgetCategory.DecompressedData);
        Assert.Equal(MemoryBudgetCategory.ReadBufferPool, MemoryBudgetCategory.TemporaryBuffers);
        Assert.Equal(MemoryBudgetCategory.Export, MemoryBudgetCategory.Exports);
        Assert.Equal(MemoryBudgetCategory.Indices, MemoryBudgetCategory.Indexes);
        Assert.Equal(MemoryBudgetCategory.Meshes, MemoryBudgetCategory.Geometry);
        Assert.Equal(MemoryBudgetCategory.Scenes, MemoryBudgetCategory.Scene3D);
        Assert.Equal(MemoryBudgetCategory.GpuResources, MemoryBudgetCategory.GraphicsResources);

        var distinctList = MemoryBudgetCategories.AllDistinct;
        Assert.Equal(23, MemoryBudgetCategories.DistinctCount);
        Assert.Equal(MemoryBudgetCategories.DistinctCount, distinctList.Count);
        Assert.Equal(distinctList.Count, distinctList.Distinct().Count());
        var enumDistinctValues = Enum.GetValues<MemoryBudgetCategory>().Distinct().OrderBy(static c => (int)c).ToArray();
        Assert.Equal(enumDistinctValues, distinctList.OrderBy(static c => (int)c).ToArray());

        var requiredDomainCategories = new[]
        {
            MemoryBudgetCategory.Metadata,
            MemoryBudgetCategory.Indexes,
            MemoryBudgetCategory.TypeTrees,
            MemoryBudgetCategory.MaterializedObjects,
            MemoryBudgetCategory.DecompressedData,
            MemoryBudgetCategory.TemporaryBuffers,
            MemoryBudgetCategory.Textures,
            MemoryBudgetCategory.Geometry,
            MemoryBudgetCategory.Animations,
            MemoryBudgetCategory.Audio,
            MemoryBudgetCategory.Video,
            MemoryBudgetCategory.Shaders,
            MemoryBudgetCategory.Scene3D,
            MemoryBudgetCategory.Exports,
            MemoryBudgetCategory.Edits,
            MemoryBudgetCategory.NativeResources,
            MemoryBudgetCategory.GraphicsResources,
            MemoryBudgetCategory.Extensions
        };
        Assert.Equal(18, requiredDomainCategories.Length);
        foreach (var domainCategory in requiredDomainCategories)
        {
            Assert.Contains(domainCategory, distinctList);
        }

        var legacyDefault = MemoryBudgetPolicy.Default;
        Assert.Equal(MemoryBudgetMode.Manual, legacyDefault.Mode);
        Assert.Null(legacyDefault.MaxTotalMemoryBytes);
        Assert.Null(legacyDefault.ExtendedCategoryBudgets);
        Assert.Equal(512L * MiB, legacyDefault.MaxDecompressionMemoryBytes);
        Assert.Equal(128L * MiB, legacyDefault.MaxReadBufferPoolBytes);
        Assert.Equal(256L * MiB, legacyDefault.MaxPreviewMemoryBytes);
        Assert.Equal(512L * MiB, legacyDefault.MaxExportMemoryBytes);
        Assert.Equal(1408L * MiB, legacyDefault.EffectiveMaxTotalMemoryBytes);
        Assert.Equal(legacyDefault.MaxReadBufferPoolBytes, legacyDefault.GetCategoryBudgetBytes(MemoryBudgetCategory.TemporaryBuffers));
        Assert.Equal(legacyDefault.MaxDecompressionMemoryBytes, legacyDefault.GetCategoryBudgetBytes(MemoryBudgetCategory.DecompressedData));
        Assert.Equal(legacyDefault.MaxExportMemoryBytes, legacyDefault.GetCategoryBudgetBytes(MemoryBudgetCategory.Exports));
        Assert.Equal(legacyDefault.MaxPreviewMemoryBytes, legacyDefault.GetCategoryBudgetBytes(MemoryBudgetCategory.Preview));
        Assert.Equal(legacyDefault.EffectiveMaxTotalMemoryBytes, legacyDefault.GetCategoryBudgetBytes(MemoryBudgetCategory.Textures));

        using var tracker = new MemoryBudgetTracker(legacyDefault);
        const long reserveSize = 4096;

        foreach (var category in distinctList)
        {
            Assert.True(tracker.TryAcquire(reserveSize, category, out var lease, WorkPriority.Batch));
            Assert.NotNull(lease);

            var activeSnapshot = tracker.GetSnapshot();
            Assert.Equal(reserveSize, activeSnapshot.CurrentReservedBytes);
            Assert.Equal(1, activeSnapshot.ActiveLeases);
            Assert.Equal(reserveSize, activeSnapshot.CategoryUsage[category].CurrentReservedBytes);
            Assert.Equal(reserveSize, activeSnapshot.CategoryUsage[category].PeakReservedBytes);
            Assert.Equal(1, activeSnapshot.CategoryUsage[category].ActiveLeases);

            lease!.Dispose();

            var releasedSnapshot = tracker.GetSnapshot();
            Assert.Equal(0L, releasedSnapshot.CurrentReservedBytes);
            Assert.Equal(0, releasedSnapshot.ActiveLeases);
            Assert.Equal(0L, releasedSnapshot.CategoryUsage[category].CurrentReservedBytes);
            Assert.Equal(reserveSize, releasedSnapshot.CategoryUsage[category].PeakReservedBytes);
            Assert.Equal(1L, releasedSnapshot.CategoryUsage[category].TotalLeases);
        }

        using var aliasTracker = new MemoryBudgetTracker(
            legacyDefault.With(maxMemoryConcurrentLeases: Math.Max(16, legacyDefault.MaxMemoryConcurrentLeases)));

        using (var decompCanonical = aliasTracker.Acquire(1024, MemoryBudgetCategory.Decompression))
        using (var decompAlias = aliasTracker.Acquire(2048, MemoryBudgetCategory.DecompressedData))
        using (var bufferCanonical = aliasTracker.Acquire(512, MemoryBudgetCategory.ReadBufferPool))
        using (var bufferAlias = aliasTracker.Acquire(1536, MemoryBudgetCategory.TemporaryBuffers))
        using (var exportCanonical = aliasTracker.Acquire(3072, MemoryBudgetCategory.Export))
        using (var exportAlias = aliasTracker.Acquire(4096, MemoryBudgetCategory.Exports))
        using (var indicesCanonical = aliasTracker.Acquire(256, MemoryBudgetCategory.Indices))
        using (var indicesAlias = aliasTracker.Acquire(768, MemoryBudgetCategory.Indexes))
        using (var meshesCanonical = aliasTracker.Acquire(512, MemoryBudgetCategory.Meshes))
        using (var meshesAlias = aliasTracker.Acquire(1024, MemoryBudgetCategory.Geometry))
        using (var scenesCanonical = aliasTracker.Acquire(128, MemoryBudgetCategory.Scenes))
        using (var scenesAlias = aliasTracker.Acquire(384, MemoryBudgetCategory.Scene3D))
        using (var gpuCanonical = aliasTracker.Acquire(640, MemoryBudgetCategory.GpuResources))
        using (var gpuAlias = aliasTracker.Acquire(1408, MemoryBudgetCategory.GraphicsResources))
        {
            var aliasSnapshot = aliasTracker.GetSnapshot();
            Assert.Equal(17_408L, aliasSnapshot.CurrentReservedBytes);
            Assert.Equal(14, aliasSnapshot.ActiveLeases);
            Assert.Equal(3072L, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Decompression].CurrentReservedBytes);
            Assert.Equal(2, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Decompression].ActiveLeases);
            Assert.Equal(2048L, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.ReadBufferPool].CurrentReservedBytes);
            Assert.Equal(2, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.ReadBufferPool].ActiveLeases);
            Assert.Equal(7168L, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Export].CurrentReservedBytes);
            Assert.Equal(2, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Export].ActiveLeases);
            Assert.Equal(1024L, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Indices].CurrentReservedBytes);
            Assert.Equal(2, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Indices].ActiveLeases);
            Assert.Equal(1536L, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Meshes].CurrentReservedBytes);
            Assert.Equal(2, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Meshes].ActiveLeases);
            Assert.Equal(512L, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Scenes].CurrentReservedBytes);
            Assert.Equal(2, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.Scenes].ActiveLeases);
            Assert.Equal(2048L, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.GpuResources].CurrentReservedBytes);
            Assert.Equal(2, aliasSnapshot.CategoryUsage[MemoryBudgetCategory.GpuResources].ActiveLeases);

            long summedCategoryBytes = aliasSnapshot.CategoryUsage.Values.Sum(static u => u.CurrentReservedBytes);
            Assert.Equal(aliasSnapshot.CurrentReservedBytes, summedCategoryBytes);
        }

        var finalSnapshot = aliasTracker.GetSnapshot();
        Assert.Equal(0L, finalSnapshot.CurrentReservedBytes);
        Assert.Equal(0, finalSnapshot.ActiveLeases);
    }

    [Fact]
    public void ConsolidatedMemoryView_DeduplicatesSharedResourceAcrossHandlesAndCombinesSourcesWithoutDoubleCounting()
    {
        var time = new FakeTimeProvider();
        var sensor = new FakeSystemMemorySensor(time);
        using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            MaxTotalMemoryBytes = 128L * MiB,
            MaxReadBufferPoolBytes = 32L * MiB,
            MaxDecompressionMemoryBytes = 64L * MiB,
            MaxPreviewMemoryBytes = 32L * MiB,
            MaxExportMemoryBytes = 32L * MiB
        });
        using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, timeProvider: time);
        var ledger = coordinator.Ledger;

        var key = new ResourceAccountingKey("project-alpha", "texture:42");
        const long resourceSize = 4L * MiB;

        var bgHandle = ledger.Track(key, MemoryBudgetCategory.Textures, ResourcePriority.BackgroundProcessing, resourceSize);
        var sceneHandle = ledger.Track(key, MemoryBudgetCategory.Textures, ResourcePriority.VisibleScene, resourceSize);
        var previewHandle = ledger.Track(key, MemoryBudgetCategory.Textures, ResourcePriority.ForegroundPreview, resourceSize);

        using (var decompLease = tracker.Acquire(2L * MiB, MemoryBudgetCategory.Decompression))
        using (var pooled = tracker.RentBuffer(8192, MemoryBudgetCategory.ReadBufferPool))
        {
            pooled.Dispose();

            var snapshot = coordinator.GetConsolidatedSnapshot();
            Assert.Equal(resourceSize, ledger.CurrentTrackedBytes);
            Assert.Equal(2L * resourceSize, ledger.AvoidedDoubleCountBytes);
            Assert.Equal(1, ledger.TrackedResourceCount);
            Assert.Equal(ResourcePriority.ForegroundPreview, ledger.GetEffectivePriority(key));

            Assert.Equal(2L * MiB, snapshot.TotalReservedLeaseBytes);
            Assert.Equal(resourceSize, snapshot.TotalDeduplicatedLedgerBytes);
            Assert.Equal(8192L, snapshot.TotalRetainedPoolBytes);
            Assert.Equal((2L * MiB) + resourceSize + 8192L, snapshot.TotalConsolidatedBytes);
            Assert.Equal(2L * resourceSize, snapshot.AvoidedDoubleCountBytes);
            Assert.Equal(1, snapshot.TrackedResourceCount);

            var textureBreakdown = snapshot.CategoryBreakdowns[MemoryBudgetCategory.Textures];
            Assert.Equal(0L, textureBreakdown.ReservedLeaseBytes);
            Assert.Equal(resourceSize, textureBreakdown.DeduplicatedLedgerBytes);
            Assert.Equal(0L, textureBreakdown.RetainedPoolBytes);
            Assert.Equal(resourceSize, textureBreakdown.TotalBytes);
            Assert.Equal(1, textureBreakdown.TrackedResourceCount);

            var poolBreakdown = snapshot.CategoryBreakdowns[MemoryBudgetCategory.ReadBufferPool];
            Assert.Equal(8192L, poolBreakdown.RetainedPoolBytes);
            Assert.Equal(8192L, poolBreakdown.TotalBytes);

            Assert.Equal(snapshot.TotalConsolidatedBytes, snapshot.CategoryBreakdowns.Values.Sum(static b => b.TotalBytes));
        }

        previewHandle.Dispose();
        Assert.Equal(resourceSize, ledger.CurrentTrackedBytes);
        Assert.Equal(resourceSize, ledger.AvoidedDoubleCountBytes);
        Assert.Equal(ResourcePriority.VisibleScene, ledger.GetEffectivePriority(key));

        sceneHandle.UpdateBytes(6L * MiB);
        Assert.Equal(6L * MiB, ledger.CurrentTrackedBytes);
        Assert.Equal(6L * MiB, ledger.AvoidedDoubleCountBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => sceneHandle.UpdateBytes(-1));

        sceneHandle.Dispose();
        Assert.Equal(6L * MiB, ledger.CurrentTrackedBytes);
        Assert.Equal(0L, ledger.AvoidedDoubleCountBytes);
        Assert.Equal(ResourcePriority.BackgroundProcessing, ledger.GetEffectivePriority(key));

        bgHandle.Dispose();
        Assert.Equal(0L, ledger.CurrentTrackedBytes);
        Assert.Equal(0L, ledger.AvoidedDoubleCountBytes);
        Assert.Equal(0, ledger.TrackedResourceCount);
        Assert.Equal(0L, tracker.TrimReadBufferPool(0) - 8192L);
    }

    [Fact]
    public void SystemMemorySensor_CapturesRealSignalsAndParsesCgroupV2AndV1LimitsDeterministically()
    {
        var time = new FakeTimeProvider();
        var sensor = new SystemMemorySensor(
            gpuBudgetProvider: () => (UsageBytes: 128L * MiB, BudgetBytes: 512L * MiB),
            defaultTempDirectory: Path.GetTempPath(),
            timeProvider: time);

        var telemetry = sensor.Capture(activeProjectCount: 3, concurrentOperationCount: 7, tempSpillDirectory: Path.GetTempPath());
        Assert.True(telemetry.TotalPhysicalMemoryBytes > 0);
        Assert.True(telemetry.AvailablePhysicalMemoryBytes > 0);
        Assert.True(telemetry.AvailablePhysicalMemoryBytes <= telemetry.TotalPhysicalMemoryBytes);
        Assert.True(telemetry.EffectiveProcessMemoryLimitBytes > 0);
        Assert.True(telemetry.ProcessWorkingSetBytes > 0);
        Assert.True(telemetry.OtherApplicationsMemoryBytes >= 0);
        Assert.InRange(telemetry.SystemMemoryLoadPercent, 0.0, 100.0);
        Assert.True(telemetry.AvailableTempDiskBytes.HasValue && telemetry.AvailableTempDiskBytes.Value > 0);
        Assert.Equal(512L * MiB, telemetry.GpuBudgetBytes);
        Assert.Equal(128L * MiB, telemetry.GpuUsageBytes);
        Assert.Equal(3, telemetry.ActiveProjectCount);
        Assert.Equal(7, telemetry.ConcurrentOperationCount);
        Assert.Equal(time.GetUtcNow(), telemetry.CapturedUtc);

        var clamped = sensor.Capture(activeProjectCount: -4, concurrentOperationCount: -9);
        Assert.Equal(0, clamped.ActiveProjectCount);
        Assert.Equal(0, clamped.ConcurrentOperationCount);

        var resilientSensor = new SystemMemorySensor(
            gpuBudgetProvider: () => throw new InvalidOperationException("GPU telemetry unavailable."),
            timeProvider: time);
        var resilientTelemetry = resilientSensor.Capture(1, 1);
        Assert.Null(resilientTelemetry.GpuBudgetBytes);
        Assert.Null(resilientTelemetry.GpuUsageBytes);
        Assert.True(resilientTelemetry.TotalPhysicalMemoryBytes > 0);

        Assert.True(SystemMemorySensor.TryParseCgroupV2Limits("2147483648", "max", "536870912", out var v2Limit, out var v2Usage));
        Assert.Equal(2L * GiB, v2Limit);
        Assert.Equal(512L * MiB, v2Usage);

        Assert.True(SystemMemorySensor.TryParseCgroupV2Limits("max", "max", "1048576", out v2Limit, out v2Usage));
        Assert.Null(v2Limit);
        Assert.Equal(MiB, v2Usage);

        Assert.True(SystemMemorySensor.TryParseCgroupV2Limits("2147483648", "1073741824", "268435456", out v2Limit, out v2Usage));
        Assert.Equal(GiB, v2Limit);
        Assert.Equal(256L * MiB, v2Usage);

        Assert.True(SystemMemorySensor.TryParseCgroupV2Limits("max", "1073741824", "268435456", out v2Limit, out v2Usage));
        Assert.Equal(GiB, v2Limit);
        Assert.Equal(256L * MiB, v2Usage);

        Assert.False(SystemMemorySensor.TryParseCgroupV2Limits("invalid", "-5", "abc", out v2Limit, out v2Usage));
        Assert.Null(v2Limit);
        Assert.Null(v2Usage);

        Assert.True(SystemMemorySensor.TryParseCgroupV1Limits("1073741824", "268435456", 8L * GiB, out var v1Limit, out var v1Usage));
        Assert.Equal(GiB, v1Limit);
        Assert.Equal(256L * MiB, v1Usage);

        Assert.True(SystemMemorySensor.TryParseCgroupV1Limits("9223372036854771712", "524288", 16L * GiB, out v1Limit, out v1Usage));
        Assert.Null(v1Limit);
        Assert.Equal(512L * 1024L, v1Usage);

        Assert.True(SystemMemorySensor.TryParseCgroupV1Limits("17179869184", "1048576", 16L * GiB, out v1Limit, out v1Usage));
        Assert.Null(v1Limit);
        Assert.Equal(MiB, v1Usage);

        Assert.False(SystemMemorySensor.TryParseCgroupV1Limits("bad", "nope", 16L * GiB, out v1Limit, out v1Usage));
        Assert.Null(v1Limit);
        Assert.Null(v1Usage);
    }

    [Fact]
    public void PressureStateMachine_RespectsEscalationHysteresisStabilizationAndRecoveryCooldown()
    {
        var time = new FakeTimeProvider();
        var sensor = new FakeSystemMemorySensor(time)
        {
            SystemMemoryLoadPercent = 50.0
        };
        var policy = new MemoryPressurePolicy
        {
            ModerateEnterRatio = 0.65,
            ModerateExitRatio = 0.55,
            ElevatedEnterRatio = 0.78,
            ElevatedExitRatio = 0.68,
            CriticalEnterRatio = 0.90,
            CriticalExitRatio = 0.80,
            DeescalationStabilizationPeriod = TimeSpan.FromSeconds(5),
            RecoveryCooldownPeriod = TimeSpan.FromSeconds(8)
        };

        using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxTotalMemoryBytes = 512L * MiB });
        using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, policy, time);

        var transitions = new List<(MemoryPressureLevel From, MemoryPressureLevel To)>();
        coordinator.PressureLevelChanged += (_, args) => transitions.Add((args.PreviousLevel, args.CurrentLevel));

        Assert.Equal(MemoryPressureLevel.Normal, coordinator.EvaluateAndApplyPressure().PressureLevel);
        Assert.Empty(transitions);

        sensor.SystemMemoryLoadPercent = 66.0;
        Assert.Equal(MemoryPressureLevel.Moderate, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 60.0;
        Assert.Equal(MemoryPressureLevel.Moderate, coordinator.EvaluateAndApplyPressure().PressureLevel);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(MemoryPressureLevel.Moderate, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 80.0;
        Assert.Equal(MemoryPressureLevel.Elevated, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 72.0;
        Assert.Equal(MemoryPressureLevel.Elevated, coordinator.EvaluateAndApplyPressure().PressureLevel);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(MemoryPressureLevel.Elevated, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 92.0;
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 84.0;
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 30.0;
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 85.0;
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);

        sensor.SystemMemoryLoadPercent = 30.0;
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);

        time.Advance(TimeSpan.FromSeconds(1));
        var recoveryDirectives = coordinator.EvaluateAndApplyPressure();
        Assert.Equal(MemoryPressureLevel.Recovery, recoveryDirectives.PressureLevel);
        Assert.False(recoveryDirectives.AllowSpeculativeOperations);
        Assert.Equal(0.35, recoveryDirectives.PrefetchScale);
        Assert.Equal(0.65, recoveryDirectives.ParallelismScale);

        time.Advance(TimeSpan.FromSeconds(7));
        Assert.Equal(MemoryPressureLevel.Recovery, coordinator.EvaluateAndApplyPressure().PressureLevel);

        time.Advance(TimeSpan.FromSeconds(1));
        var normalDirectives = coordinator.EvaluateAndApplyPressure();
        Assert.Equal(MemoryPressureLevel.Normal, normalDirectives.PressureLevel);
        Assert.True(normalDirectives.AllowSpeculativeOperations);
        Assert.Equal(1.0, normalDirectives.PrefetchScale);
        Assert.Equal(1.0, normalDirectives.ParallelismScale);

        Assert.Equal(
            new[]
            {
                (MemoryPressureLevel.Normal, MemoryPressureLevel.Moderate),
                (MemoryPressureLevel.Moderate, MemoryPressureLevel.Elevated),
                (MemoryPressureLevel.Elevated, MemoryPressureLevel.Critical),
                (MemoryPressureLevel.Critical, MemoryPressureLevel.Recovery),
                (MemoryPressureLevel.Recovery, MemoryPressureLevel.Normal)
            },
            transitions);
    }

    [Fact]
    public void ProgressiveRecoveryStrategies_InvokeAllTwelveActionsRespectDiskSpillAndCancelOnlyEligiblePrioritiesInOrder()
    {
        var time = new FakeTimeProvider();
        var sensor = new FakeSystemMemorySensor(time)
        {
            AvailableTempDiskBytes = 2L * GiB,
            SystemMemoryLoadPercent = 66.0
        };
        var policy = new MemoryPressurePolicy
        {
            MinTempDiskFreeBytesForSpill = 256L * MiB
        };

        using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            MaxTotalMemoryBytes = 100L * MiB,
            MaxReadBufferPoolBytes = 100L * MiB,
            MaxDecompressionMemoryBytes = 100L * MiB,
            MaxPreviewMemoryBytes = 100L * MiB,
            MaxExportMemoryBytes = 100L * MiB
        });
        using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, policy, time);

        var allFlags = new[]
        {
            MemoryRecoveryAction.DiscardExpiredEntries,
            MemoryRecoveryAction.ShrinkUnusedCaches,
            MemoryRecoveryAction.UnloadInactivePreviews,
            MemoryRecoveryAction.ReleaseOffViewportThumbnails,
            MemoryRecoveryAction.RemoveUnreferencedGraphicsResources,
            MemoryRecoveryAction.ReducePrefetch,
            MemoryRecoveryAction.ReduceParallelism,
            MemoryRecoveryAction.ReduceSpeculativeOperations,
            MemoryRecoveryAction.MigrateTempBuffersToDiskSpill,
            MemoryRecoveryAction.SuspendSecondaryTasks,
            MemoryRecoveryAction.DeferUnnecessaryMaterializations,
            MemoryRecoveryAction.CancelIncompatibleOperations
        };

        var participants = allFlags.ToDictionary(
            flag => flag,
            flag => new RecordingRecoveryParticipant(
                name: flag.ToString(),
                category: MemoryBudgetCategory.Preview,
                priority: ResourcePriority.BackgroundProcessing,
                supportedActions: flag,
                handler: _ => new MemoryRecoveryResult(ReclaimedBytes: 1024, ItemsEvicted: 1, SkippedPinnedItems: 2, SpilledToDisk: flag == MemoryRecoveryAction.MigrateTempBuffersToDiskSpill)));

        var registrations = new List<IDisposable>();
        try
        {
            foreach (var participant in participants.Values)
            {
                registrations.Add(coordinator.RegisterRecoveryParticipant(participant));
            }

            registrations.Add(coordinator.RegisterRecoveryParticipant(new RecordingRecoveryParticipant(
                name: "faulting-participant",
                category: MemoryBudgetCategory.Extensions,
                priority: ResourcePriority.Speculative,
                supportedActions: MemoryRecoveryAction.DiscardExpiredEntries,
                handler: _ => throw new InvalidOperationException("Isolated recovery failure."))));

            using (var rented = tracker.RentBuffer(64 * 1024, MemoryBudgetCategory.ReadBufferPool))
            {
                rented.Dispose();
            }

            var cancelOrder = new List<string>();
            registrations.Add(coordinator.RegisterCancellableOperation("op-active", ResourcePriority.ActiveInteraction, 10L * MiB, () => cancelOrder.Add("ActiveInteraction")));
            registrations.Add(coordinator.RegisterCancellableOperation("op-background", ResourcePriority.BackgroundProcessing, 10L * MiB, () => cancelOrder.Add("BackgroundProcessing")));
            registrations.Add(coordinator.RegisterCancellableOperation("op-prefetch", ResourcePriority.Prefetch, 10L * MiB, () => cancelOrder.Add("Prefetch")));
            registrations.Add(coordinator.RegisterCancellableOperation("op-speculative", ResourcePriority.Speculative, 10L * MiB, () => cancelOrder.Add("Speculative")));

            var moderate = coordinator.EvaluateAndApplyPressure();
            Assert.Equal(MemoryPressureLevel.Moderate, moderate.PressureLevel);
            Assert.True(moderate.PrefetchScale < 1.0);
            Assert.Equal(0.50, moderate.PrefetchScale);
            Assert.Equal(0.85, moderate.ParallelismScale);
            Assert.True(moderate.AllowSpeculativeOperations);
            Assert.False(moderate.ShouldSpillTemporaryBuffersToDisk);
            Assert.Single(participants[MemoryRecoveryAction.DiscardExpiredEntries].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.ShrinkUnusedCaches].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.UnloadInactivePreviews].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.ReleaseOffViewportThumbnails].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.ReducePrefetch].Invocations);
            Assert.Equal(0.75, participants[MemoryRecoveryAction.ShrinkUnusedCaches].Invocations[0].CacheRetentionFactor);
            Assert.Empty(participants[MemoryRecoveryAction.RemoveUnreferencedGraphicsResources].Invocations);
            Assert.Empty(participants[MemoryRecoveryAction.ReduceParallelism].Invocations);
            Assert.Empty(participants[MemoryRecoveryAction.ReduceSpeculativeOperations].Invocations);
            Assert.Empty(participants[MemoryRecoveryAction.MigrateTempBuffersToDiskSpill].Invocations);
            Assert.Empty(participants[MemoryRecoveryAction.SuspendSecondaryTasks].Invocations);
            Assert.Empty(participants[MemoryRecoveryAction.DeferUnnecessaryMaterializations].Invocations);
            Assert.Empty(participants[MemoryRecoveryAction.CancelIncompatibleOperations].Invocations);

            sensor.SystemMemoryLoadPercent = 80.0;
            sensor.AvailableTempDiskBytes = 2L * GiB;
            var elevatedWithSpill = coordinator.EvaluateAndApplyPressure();
            Assert.Equal(MemoryPressureLevel.Elevated, elevatedWithSpill.PressureLevel);
            Assert.False(elevatedWithSpill.AllowSpeculativeOperations);
            Assert.True(elevatedWithSpill.ShouldSpillTemporaryBuffersToDisk);
            Assert.True(tracker.PreferDiskSpill);
            Assert.Equal(0.50, elevatedWithSpill.ParallelismScale);
            Assert.Equal(0.25, elevatedWithSpill.PrefetchScale);
            Assert.Single(participants[MemoryRecoveryAction.RemoveUnreferencedGraphicsResources].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.ReduceParallelism].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.ReduceSpeculativeOperations].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.MigrateTempBuffersToDiskSpill].Invocations);
            Assert.True(participants[MemoryRecoveryAction.MigrateTempBuffersToDiskSpill].Invocations[0].DiskSpillAllowed);
            Assert.Equal(0.25, participants[MemoryRecoveryAction.ShrinkUnusedCaches].Invocations[1].CacheRetentionFactor);
            Assert.Empty(participants[MemoryRecoveryAction.SuspendSecondaryTasks].Invocations);
            Assert.Empty(participants[MemoryRecoveryAction.DeferUnnecessaryMaterializations].Invocations);

            sensor.AvailableTempDiskBytes = 64L * MiB;
            var elevatedLowDisk = coordinator.EvaluateAndApplyPressure();
            Assert.Equal(MemoryPressureLevel.Elevated, elevatedLowDisk.PressureLevel);
            Assert.False(elevatedLowDisk.ShouldSpillTemporaryBuffersToDisk);
            Assert.False(tracker.PreferDiskSpill);
            Assert.False(elevatedLowDisk.ActiveActions.HasFlag(MemoryRecoveryAction.MigrateTempBuffersToDiskSpill));
            Assert.Single(participants[MemoryRecoveryAction.MigrateTempBuffersToDiskSpill].Invocations);

            using var pressureLease = tracker.Acquire(95L * MiB, MemoryBudgetCategory.Decompression);
            using (var preCriticalPool = tracker.RentBuffer(64 * 1024, MemoryBudgetCategory.ReadBufferPool))
            {
                preCriticalPool.Dispose();
            }
            Assert.Equal(64L * 1024L, tracker.GetSnapshot().PooledBufferRetainedBytes);

            sensor.AvailableTempDiskBytes = 2L * GiB;
            sensor.SystemMemoryLoadPercent = 92.0;
            var critical = coordinator.EvaluateAndApplyPressure();
            Assert.Equal(MemoryPressureLevel.Critical, critical.PressureLevel);
            Assert.True(critical.SuspendSecondaryTasks);
            Assert.True(critical.DeferUnnecessaryMaterializations);
            Assert.False(critical.AllowSpeculativeOperations);
            Assert.Equal(0.0, critical.PrefetchScale);
            Assert.Equal(0.25, critical.ParallelismScale);
            Assert.True(critical.ShouldSpillTemporaryBuffersToDisk);
            Assert.Single(participants[MemoryRecoveryAction.SuspendSecondaryTasks].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.DeferUnnecessaryMaterializations].Invocations);
            Assert.Single(participants[MemoryRecoveryAction.CancelIncompatibleOperations].Invocations);
            Assert.Equal(0.0, participants[MemoryRecoveryAction.ShrinkUnusedCaches].Invocations[3].CacheRetentionFactor);
            Assert.Equal(0L, tracker.GetSnapshot().PooledBufferRetainedBytes);

            Assert.Equal(new[] { "Speculative", "Prefetch", "BackgroundProcessing" }, cancelOrder);

            var summary = coordinator.LastRecoverySummary;
            Assert.NotNull(summary);
            Assert.Equal(MemoryPressureLevel.Critical, summary!.Level);
            Assert.Equal(3, summary.OperationsCancelled);
            Assert.Equal(12, summary.ParticipantsInvoked);
            Assert.True(summary.TotalReclaimedBytes >= 12L * 1024L);
            Assert.Equal(12, summary.TotalItemsEvicted);
            Assert.Equal(24, summary.TotalPinnedSkipped);
        }
        finally
        {
            foreach (var reg in registrations)
            {
                reg.Dispose();
            }
        }
    }

    [Fact]
    public async Task ConcurrentReservationAndResize_EnforcesCollectiveBudgetWithoutDeadlocksOrLeaks()
    {
        const long collectiveBudget = 64L * MiB;
        const long leaseBytes = 8L * MiB;
        const int workerCount = 24;

        var policy = new MemoryBudgetPolicy
        {
            MaxTotalMemoryBytes = collectiveBudget,
            MaxDecompressionMemoryBytes = collectiveBudget,
            MaxReadBufferPoolBytes = collectiveBudget,
            MaxPreviewMemoryBytes = collectiveBudget,
            MaxExportMemoryBytes = collectiveBudget,
            MaxMemoryConcurrentLeases = 32
        };

        var categories = new[]
        {
            MemoryBudgetCategory.Decompression,
            MemoryBudgetCategory.Textures,
            MemoryBudgetCategory.Meshes,
            MemoryBudgetCategory.Export,
            MemoryBudgetCategory.Preview,
            MemoryBudgetCategory.ReadBufferPool
        };

        using var tracker = new MemoryBudgetTracker(policy);

        long observedReserved = 0;
        long observedPeak = 0;
        int tryAcquireSuccesses = 0;

        static void RecordPeak(ref long targetPeak, long candidate)
        {
            while (true)
            {
                long current = Volatile.Read(ref targetPeak);
                if (candidate <= current)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref targetPeak, candidate, current) == current)
                {
                    return;
                }
            }
        }

        var tryStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tryTasks = Enumerable.Range(0, workerCount).Select(i => Task.Run(async () =>
        {
            await tryStart.Task;
            var category = categories[i % categories.Length];
            if (tracker.TryAcquire(leaseBytes, category, out var lease, WorkPriority.Batch) && lease != null)
            {
                try
                {
                    Interlocked.Increment(ref tryAcquireSuccesses);
                    long current = Interlocked.Add(ref observedReserved, leaseBytes);
                    RecordPeak(ref observedPeak, current);

                    if (tracker.TryResizeLease(lease, leaseBytes + (4L * MiB)))
                    {
                        long grown = Interlocked.Add(ref observedReserved, 4L * MiB);
                        RecordPeak(ref observedPeak, grown);
                        await Task.Yield();
                        Interlocked.Add(ref observedReserved, -(4L * MiB));
                        Assert.True(tracker.TryResizeLease(lease, leaseBytes));
                    }

                    await Task.Yield();
                }
                finally
                {
                    Interlocked.Add(ref observedReserved, -leaseBytes);
                    lease.Dispose();
                }
            }
        })).ToArray();

        tryStart.SetResult();
        await Task.WhenAll(tryTasks);

        Assert.True(tryAcquireSuccesses > 0);
        Assert.True(observedPeak <= collectiveBudget);
        var afterTry = tracker.GetSnapshot();
        Assert.True(afterTry.PeakReservedBytes <= collectiveBudget);
        Assert.Equal(0L, afterTry.CurrentReservedBytes);
        Assert.Equal(0, afterTry.ActiveLeases);

        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        long asyncObservedReserved = 0;
        long asyncObservedPeak = 0;
        var asyncStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asyncTasks = Enumerable.Range(0, workerCount).Select(i => Task.Run(async () =>
        {
            await asyncStart.Task;
            var category = categories[i % categories.Length];
            using var lease = await tracker.AcquireAsync(leaseBytes, category, ResourcePriority.ExplicitOperation, safetyCts.Token);
            long current = Interlocked.Add(ref asyncObservedReserved, leaseBytes);
            RecordPeak(ref asyncObservedPeak, current);

            await Task.Yield();

            Assert.True(tracker.TryResizeLease(lease, leaseBytes / 2));
            Interlocked.Add(ref asyncObservedReserved, -(leaseBytes / 2));

            await Task.Yield();

            Interlocked.Add(ref asyncObservedReserved, -(leaseBytes / 2));
        })).ToArray();

        asyncStart.SetResult();
        await Task.WhenAll(asyncTasks);

        Assert.True(asyncObservedPeak <= collectiveBudget);
        var afterAsync = tracker.GetSnapshot();
        Assert.True(afterAsync.PeakReservedBytes <= collectiveBudget);
        Assert.Equal(0L, afterAsync.CurrentReservedBytes);
        Assert.Equal(0, afterAsync.ActiveLeases);
        Assert.True(afterAsync.BackpressureWaits > 0);

        using var held = tracker.Acquire(collectiveBudget, MemoryBudgetCategory.Decompression);
        var waiterTask = tracker.AcquireAsync(16L * MiB, MemoryBudgetCategory.Decompression, safetyCts.Token).AsTask();
        Assert.False(waiterTask.IsCompleted);
        Assert.False(tracker.TryResizeLease(held, collectiveBudget + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.TryResizeLease(held, -1));
        Assert.True(tracker.TryResizeLease(held, collectiveBudget - (16L * MiB)));
        using var woke = await waiterTask;
        Assert.Equal(16L * MiB, woke.ReservedBytes);

        using var otherTracker = new MemoryBudgetTracker(policy);
        Assert.Throws<InvalidOperationException>(() => otherTracker.TryResizeLease(held, 1024));
        held.Dispose();
        Assert.False(tracker.TryResizeLease(held, 1024));
        Assert.False(otherTracker.TryResizeLease(held, 1024));
    }

    [Fact]
    public void StartPinnedHandle_DisposeDecrementsPinCountAndRemovesEntryCleanly()
    {
        var ledger = new ConsolidatedMemoryLedger();
        var soloKey = new ResourceAccountingKey("project", "solo-pinned");

        var soloHandle = ledger.Track(soloKey, MemoryBudgetCategory.Textures, ResourcePriority.VisibleScene, 4096, startPinned: true);
        Assert.True(soloHandle.IsPinned);
        Assert.True(ledger.IsPinned(soloKey));
        Assert.Equal(1, ledger.GetPinCount(soloKey));
        Assert.Equal(4096L, ledger.CurrentTrackedBytes);
        Assert.Empty(ledger.GetEvictableCandidates());

        soloHandle.Dispose();
        soloHandle.Dispose();
        Assert.False(soloHandle.IsPinned);
        Assert.False(ledger.IsPinned(soloKey));
        Assert.Equal(0, ledger.GetPinCount(soloKey));
        Assert.Equal(0L, ledger.CurrentTrackedBytes);
        Assert.Equal(0, ledger.TrackedResourceCount);

        var extraPinKey = new ResourceAccountingKey("project", "extra-pin");
        var handleWithExtra = ledger.Track(extraPinKey, MemoryBudgetCategory.Geometry, ResourcePriority.VisibleScene, 2048, startPinned: true);
        var extraPin = handleWithExtra.Pin();
        Assert.Equal(2, ledger.GetPinCount(extraPinKey));

        handleWithExtra.Dispose();
        Assert.Equal(1, ledger.GetPinCount(extraPinKey));
        Assert.True(ledger.IsPinned(extraPinKey));
        Assert.Equal(0L, ledger.CurrentTrackedBytes);

        extraPin.Dispose();
        Assert.Equal(0, ledger.GetPinCount(extraPinKey));
        Assert.False(ledger.IsPinned(extraPinKey));
        Assert.Equal(0, ledger.TrackedResourceCount);

        var sharedKey = new ResourceAccountingKey("project", "shared-pin");
        var pinnedHolder = ledger.Track(sharedKey, MemoryBudgetCategory.Shaders, ResourcePriority.ForegroundPreview, 1024, startPinned: true);
        var unpinnedHolder = ledger.Track(sharedKey, MemoryBudgetCategory.Shaders, ResourcePriority.BackgroundProcessing, 1024, startPinned: false);
        Assert.Equal(1, ledger.GetPinCount(sharedKey));
        Assert.Empty(ledger.GetEvictableCandidates());

        pinnedHolder.Dispose();
        Assert.Equal(0, ledger.GetPinCount(sharedKey));
        Assert.False(ledger.IsPinned(sharedKey));
        Assert.Equal(1024L, ledger.CurrentTrackedBytes);
        var evictable = Assert.Single(ledger.GetEvictableCandidates());
        Assert.Equal(sharedKey, evictable.Key);
        Assert.Equal(ResourcePriority.BackgroundProcessing, evictable.EffectivePriority);

        unpinnedHolder.Dispose();
        Assert.Equal(0L, ledger.CurrentTrackedBytes);
        Assert.Equal(0, ledger.TrackedResourceCount);
    }

    [Fact]
    public void StaleKeyCrossGeneration_DisposingOldHandleOrPinNeverMutatesNewGeneration()
    {
        var ledger = new ConsolidatedMemoryLedger();
        var key = new ResourceAccountingKey("project", "reused-resource");

        var gen1Handle = ledger.Track(key, MemoryBudgetCategory.Textures, ResourcePriority.VisibleScene, 4096);
        var gen1Pin = gen1Handle.Pin();
        Assert.Equal(1, ledger.GetPinCount(key));

        gen1Handle.Dispose();
        Assert.False(gen1Handle.IsPinned);
        Assert.Throws<ObjectDisposedException>(() => gen1Handle.Pin());
        Assert.Equal(1, ledger.GetPinCount(key));
        Assert.Equal(0L, ledger.CurrentTrackedBytes);

        var gen2Handle = ledger.Track(key, MemoryBudgetCategory.Textures, ResourcePriority.ForegroundPreview, 8192, startPinned: true);
        Assert.True(gen2Handle.IsPinned);
        Assert.True(ledger.IsPinned(key));
        Assert.Equal(1, ledger.GetPinCount(key));
        Assert.Equal(8192L, ledger.CurrentTrackedBytes);

        gen1Pin.Dispose();
        gen1Handle.UpdateBytes(1);
        gen1Handle.Touch();
        gen1Handle.Dispose();

        Assert.True(gen2Handle.IsPinned);
        Assert.True(ledger.IsPinned(key));
        Assert.Equal(1, ledger.GetPinCount(key));
        Assert.Equal(8192L, ledger.CurrentTrackedBytes);
        Assert.Empty(ledger.GetEvictableCandidates());
        Assert.Throws<ObjectDisposedException>(() => gen1Handle.Pin());

        var gen2ExtraPin = gen2Handle.Pin();
        Assert.Equal(2, ledger.GetPinCount(key));
        gen2ExtraPin.Dispose();
        Assert.Equal(1, ledger.GetPinCount(key));

        gen2Handle.Dispose();
        Assert.False(ledger.IsPinned(key));
        Assert.Equal(0, ledger.GetPinCount(key));
        Assert.Equal(0L, ledger.CurrentTrackedBytes);
        Assert.Equal(0, ledger.TrackedResourceCount);
    }

    [Fact]
    public void AdaptiveBudgetScaling_RespectsSmallContainersScalesToGiantWorkstationsAndHandlesExhaustedRam()
    {
        var time = new FakeTimeProvider();

        var smallContainerSensor = new FakeSystemMemorySensor(time)
        {
            TotalPhysicalMemoryBytes = 32L * GiB,
            AvailablePhysicalMemoryBytes = 12L * GiB,
            OtherApplicationsMemoryBytes = 20L * GiB,
            EffectiveProcessMemoryLimitBytes = 32L * MiB,
            ContainerMemoryLimitBytes = 32L * MiB,
            ContainerMemoryUsageBytes = 4L * MiB,
            IsContainerLimitActive = true,
            ProcessWorkingSetBytes = 4L * MiB,
            SystemMemoryLoadPercent = 62.5
        };
        using (var smallTracker = new MemoryBudgetTracker(MemoryBudgetPolicy.CreateAdaptive()))
        using (var smallCoordinator = new AdaptiveMemoryCoordinator(smallTracker, smallContainerSensor, timeProvider: time))
        {
            var directives = smallCoordinator.EvaluateAndApplyPressure();
            Assert.True(directives.EffectiveAdaptiveBudgetBytes > 0);
            Assert.True(directives.EffectiveAdaptiveBudgetBytes < 32L * MiB);
            Assert.Equal(16L * MiB, directives.EffectiveAdaptiveBudgetBytes);
            Assert.Equal(16L * MiB, smallTracker.EffectiveMaxTotalMemoryBytes);
        }

        var workstationSensor = new FakeSystemMemorySensor(time)
        {
            TotalPhysicalMemoryBytes = 256L * GiB,
            AvailablePhysicalMemoryBytes = 200L * GiB,
            EffectiveProcessMemoryLimitBytes = 256L * GiB,
            OtherApplicationsMemoryBytes = 56L * GiB,
            ProcessWorkingSetBytes = 1L * GiB,
            SystemMemoryLoadPercent = 22.0,
            GpuBudgetBytes = 48L * GiB,
            GpuUsageBytes = 2L * GiB
        };
        var adaptivePolicy = MemoryBudgetPolicy.CreateAdaptive();
        Assert.Equal(Math.Max(1, Environment.ProcessorCount), adaptivePolicy.MaxCpuConcurrency);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount), adaptivePolicy.MaxIoConcurrency);
        Assert.Equal(Math.Max(2, Environment.ProcessorCount * 4), adaptivePolicy.MaxMemoryConcurrentLeases);

        using (var wsTracker = new MemoryBudgetTracker(adaptivePolicy))
        using (var wsCoordinator = new AdaptiveMemoryCoordinator(wsTracker, workstationSensor, timeProvider: time))
        {
            var directives = wsCoordinator.EvaluateAndApplyPressure();
            Assert.Equal(128L * GiB, directives.EffectiveAdaptiveBudgetBytes);
            Assert.Equal(128L * GiB, wsTracker.EffectiveMaxTotalMemoryBytes);
            Assert.True(wsTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression) > 10L * GiB);
            Assert.True(wsTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export) > 10L * GiB);
            Assert.True(wsTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Preview) > 10L * GiB);
            Assert.True(wsTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.ReadBufferPool) > 10L * GiB);
            Assert.Equal(64L * GiB, wsTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression));
            Assert.Equal(64L * GiB, wsTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export));
        }

        using (var partialOverrideTracker = new MemoryBudgetTracker(MemoryBudgetPolicy.CreateAdaptive(maxDecompressionMemoryBytes: 256L * MiB)))
        using (var partialOverrideCoordinator = new AdaptiveMemoryCoordinator(partialOverrideTracker, workstationSensor, timeProvider: time))
        {
            partialOverrideCoordinator.EvaluateAndApplyPressure();
            Assert.Equal(256L * MiB, partialOverrideTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression));
            Assert.Equal(64L * GiB, partialOverrideTracker.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export));
        }

        var exhaustedSensor = new FakeSystemMemorySensor(time)
        {
            TotalPhysicalMemoryBytes = 16L * GiB,
            AvailablePhysicalMemoryBytes = 0L,
            ProcessWorkingSetBytes = 0L,
            EffectiveProcessMemoryLimitBytes = 16L * GiB,
            OtherApplicationsMemoryBytes = 16L * GiB,
            SystemMemoryLoadPercent = 100.0
        };
        using (var exhaustedTracker = new MemoryBudgetTracker(MemoryBudgetPolicy.CreateAdaptive()))
        using (var exhaustedCoordinator = new AdaptiveMemoryCoordinator(
            exhaustedTracker,
            exhaustedSensor,
            new MemoryPressurePolicy { MinAdaptiveBudgetBytes = 1L * MiB },
            time))
        {
            var directives = exhaustedCoordinator.EvaluateAndApplyPressure();
            Assert.Equal(1L * MiB, directives.EffectiveAdaptiveBudgetBytes);
            Assert.True(directives.EffectiveAdaptiveBudgetBytes < 8L * GiB);
        }

        var nanSensor = new FakeSystemMemorySensor(time)
        {
            SystemMemoryLoadPercent = double.NaN
        };
        using (var nanTracker = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxTotalMemoryBytes = 64L * MiB }))
        using (var nanCoordinator = new AdaptiveMemoryCoordinator(nanTracker, nanSensor, timeProvider: time))
        {
            var directives = nanCoordinator.EvaluateAndApplyPressure();
            Assert.True(double.IsFinite(directives.EffectiveUtilizationRatio));
            Assert.Equal(MemoryPressureLevel.Normal, directives.PressureLevel);
        }
    }

    [Fact]
    public void HysteresisDeescalation_AvoidsRecoveryBounceAndHonorsZeroStabilizationPeriods()
    {
        var time = new FakeTimeProvider();
        var sensor = new FakeSystemMemorySensor(time) { SystemMemoryLoadPercent = 40.0 };
        var defaultPolicy = new MemoryPressurePolicy
        {
            ModerateEnterRatio = 0.65,
            ModerateExitRatio = 0.55,
            ElevatedEnterRatio = 0.78,
            ElevatedExitRatio = 0.68,
            CriticalEnterRatio = 0.90,
            CriticalExitRatio = 0.80,
            DeescalationStabilizationPeriod = TimeSpan.FromSeconds(5),
            RecoveryCooldownPeriod = TimeSpan.FromSeconds(8)
        };

        using (var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxTotalMemoryBytes = 512L * MiB }))
        using (var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, defaultPolicy, time))
        {
            var transitions = new List<(MemoryPressureLevel From, MemoryPressureLevel To)>();
            coordinator.PressureLevelChanged += (_, args) => transitions.Add((args.PreviousLevel, args.CurrentLevel));

            sensor.SystemMemoryLoadPercent = 92.0;
            Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);

            sensor.SystemMemoryLoadPercent = 79.0;
            Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
            time.Advance(TimeSpan.FromSeconds(4));
            Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(MemoryPressureLevel.Elevated, coordinator.EvaluateAndApplyPressure().PressureLevel);
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(MemoryPressureLevel.Elevated, coordinator.EvaluateAndApplyPressure().PressureLevel);

            sensor.SystemMemoryLoadPercent = 66.0;
            Assert.Equal(MemoryPressureLevel.Elevated, coordinator.EvaluateAndApplyPressure().PressureLevel);
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(MemoryPressureLevel.Moderate, coordinator.EvaluateAndApplyPressure().PressureLevel);

            sensor.SystemMemoryLoadPercent = 92.0;
            Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);

            sensor.SystemMemoryLoadPercent = 30.0;
            Assert.Equal(MemoryPressureLevel.Critical, coordinator.EvaluateAndApplyPressure().PressureLevel);
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(MemoryPressureLevel.Recovery, coordinator.EvaluateAndApplyPressure().PressureLevel);
            time.Advance(TimeSpan.FromSeconds(8));
            Assert.Equal(MemoryPressureLevel.Normal, coordinator.EvaluateAndApplyPressure().PressureLevel);

            Assert.Equal(
                new[]
                {
                    (MemoryPressureLevel.Normal, MemoryPressureLevel.Critical),
                    (MemoryPressureLevel.Critical, MemoryPressureLevel.Elevated),
                    (MemoryPressureLevel.Elevated, MemoryPressureLevel.Moderate),
                    (MemoryPressureLevel.Moderate, MemoryPressureLevel.Critical),
                    (MemoryPressureLevel.Critical, MemoryPressureLevel.Recovery),
                    (MemoryPressureLevel.Recovery, MemoryPressureLevel.Normal)
                },
                transitions);
        }

        var zeroPolicy = new MemoryPressurePolicy
        {
            DeescalationStabilizationPeriod = TimeSpan.Zero,
            RecoveryCooldownPeriod = TimeSpan.Zero
        };
        using (var zeroTracker = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxTotalMemoryBytes = 512L * MiB }))
        using (var zeroCoordinator = new AdaptiveMemoryCoordinator(zeroTracker, sensor, zeroPolicy, time))
        {
            sensor.SystemMemoryLoadPercent = 92.0;
            Assert.Equal(MemoryPressureLevel.Critical, zeroCoordinator.EvaluateAndApplyPressure().PressureLevel);

            sensor.SystemMemoryLoadPercent = 30.0;
            Assert.Equal(MemoryPressureLevel.Recovery, zeroCoordinator.EvaluateAndApplyPressure().PressureLevel);
            Assert.Equal(MemoryPressureLevel.Normal, zeroCoordinator.EvaluateAndApplyPressure().PressureLevel);
        }
    }

    [Fact]
    public void ExtendedCategoryBudgets_AreImmutableAndContributeToEffectiveTotal()
    {
        var mutableSource = new Dictionary<MemoryBudgetCategory, long>
        {
            [MemoryBudgetCategory.Decompression] = 100L * MiB,
            [MemoryBudgetCategory.Textures] = 200L * MiB
        };

        var policy = new MemoryBudgetPolicy
        {
            ExtendedCategoryBudgets = mutableSource
        };

        mutableSource[MemoryBudgetCategory.Decompression] = 1L * MiB;
        mutableSource[MemoryBudgetCategory.Audio] = 50L * MiB;

        Assert.NotNull(policy.ExtendedCategoryBudgets);
        Assert.Equal(100L * MiB, policy.GetCategoryBudgetBytes(MemoryBudgetCategory.Decompression));
        Assert.Equal(200L * MiB, policy.GetCategoryBudgetBytes(MemoryBudgetCategory.Textures));
        Assert.False(policy.ExtendedCategoryBudgets!.ContainsKey(MemoryBudgetCategory.Audio));
        Assert.Equal(
            (100L * MiB) + MemoryBudgetPolicy.DefaultMaxReadBufferPoolBytes + MemoryBudgetPolicy.DefaultMaxPreviewMemoryBytes + MemoryBudgetPolicy.DefaultMaxExportMemoryBytes,
            policy.EffectiveMaxTotalMemoryBytes);

        var dictionaryView = Assert.IsAssignableFrom<IDictionary<MemoryBudgetCategory, long>>(policy.ExtendedCategoryBudgets);
        Assert.Throws<NotSupportedException>(() => dictionaryView[MemoryBudgetCategory.Decompression] = 1L);
        Assert.Throws<NotSupportedException>(() => dictionaryView.Add(MemoryBudgetCategory.Audio, 1L));
    }

    [Fact]
    public void PriorityOrderingAndPinImmunity_ProtectPinnedResourcesAcrossLedgerAndAssetLruCache()
    {
        var ledger = new ConsolidatedMemoryLedger();
        var priorities = new[]
        {
            ResourcePriority.ActiveInteraction,
            ResourcePriority.Speculative,
            ResourcePriority.ForegroundPreview,
            ResourcePriority.BackgroundProcessing,
            ResourcePriority.VisibleScene,
            ResourcePriority.Prefetch,
            ResourcePriority.ExplicitOperation
        };

        var handles = new Dictionary<ResourcePriority, TrackedResourceHandle>();
        try
        {
            foreach (var priority in priorities)
            {
                var key = new ResourceAccountingKey("scene", priority.ToString());
                handles[priority] = ledger.Track(key, MemoryBudgetCategory.Textures, priority, byteSize: 1024);

                var expectedWorkPriority = priority >= ResourcePriority.ExplicitOperation
                    ? WorkPriority.Interactive
                    : WorkPriority.Batch;
                Assert.Equal(expectedWorkPriority, priority.ToWorkPriority());
            }

            Assert.Equal(ResourcePriority.ActiveInteraction, ResourcePriorityExtensions.FromWorkPriority(WorkPriority.Interactive));
            Assert.Equal(ResourcePriority.BackgroundProcessing, ResourcePriorityExtensions.FromWorkPriority(WorkPriority.Batch));

            var specPin1 = handles[ResourcePriority.Speculative].Pin();
            var specPin2 = handles[ResourcePriority.Speculative].Pin();
            var scenePin = handles[ResourcePriority.VisibleScene].Pin();

            Assert.True(ledger.IsPinned(handles[ResourcePriority.Speculative].Key));
            Assert.Equal(2, ledger.GetPinCount(handles[ResourcePriority.Speculative].Key));
            Assert.True(handles[ResourcePriority.VisibleScene].IsPinned);

            var candidatesWhilePinned = ledger.GetEvictableCandidates();
            Assert.Equal(
                new[]
                {
                    ResourcePriority.Prefetch,
                    ResourcePriority.BackgroundProcessing,
                    ResourcePriority.ExplicitOperation,
                    ResourcePriority.ForegroundPreview,
                    ResourcePriority.ActiveInteraction
                },
                candidatesWhilePinned.Select(static c => c.EffectivePriority).ToArray());

            specPin1.Dispose();
            specPin1.Dispose();
            Assert.True(ledger.IsPinned(handles[ResourcePriority.Speculative].Key));
            Assert.Equal(1, ledger.GetPinCount(handles[ResourcePriority.Speculative].Key));

            specPin2.Dispose();
            Assert.False(ledger.IsPinned(handles[ResourcePriority.Speculative].Key));
            var candidatesAfterUnpin = ledger.GetEvictableCandidates();
            Assert.Equal(ResourcePriority.Speculative, candidatesAfterUnpin[0].EffectivePriority);
            Assert.DoesNotContain(candidatesAfterUnpin, static c => c.EffectivePriority == ResourcePriority.VisibleScene);

            scenePin.Dispose();
            Assert.Equal(7, ledger.GetEvictableCandidates().Count);
        }
        finally
        {
            foreach (var handle in handles.Values)
            {
                handle.Dispose();
            }
        }

        var sf = CreateSyntheticSerializedFile("pin_immunity.assets", "pin_immunity.assets");
        var cache = new AssetsManager.AssetLruCache(capacity: 16, maxByteBudget: 1_600_000L);
        var (handleA, shaderA) = CreateShaderHandle(sf, 101, 512_000);
        var (handleB, shaderB) = CreateShaderHandle(sf, 102, 512_000);
        var (handleC, shaderC) = CreateShaderHandle(sf, 103, 512_000);

        var pinA = cache.PinHandle(handleA);
        Assert.True(cache.IsHandlePinned(handleA));
        Assert.False(cache.IsHandlePinned(handleB));

        cache.RecordAccess(handleA);
        cache.RecordAccess(handleB);
        cache.RecordAccess(handleC);
        Assert.Equal(3, cache.Count);

        cache.MaxByteBudget = 100_000L;
        Assert.Equal(1, cache.Count);
        Assert.Same(shaderA, handleA.RealObject);
        Assert.Null(handleB.RealObject);
        Assert.Null(handleC.RealObject);

        cache.MaxByteBudget = 1_600_000L;
        handleB.RealObject = shaderB;
        handleC.RealObject = shaderC;
        sf.AddObject(shaderB);
        sf.AddObject(shaderC);
        cache.RecordAccess(handleB);
        cache.RecordAccess(handleC);
        Assert.Equal(3, cache.Count);

        shaderA.compressedBlob = new byte[700_000];
        shaderB.compressedBlob = new byte[700_000];
        shaderC.compressedBlob = new byte[700_000];

        int oversizedEvicted = cache.EvictOversizedEntriesExcept(handleB.UniqueID);
        Assert.Equal(1, oversizedEvicted);
        Assert.Same(shaderA, handleA.RealObject);
        Assert.Same(shaderB, handleB.RealObject);
        Assert.Null(handleC.RealObject);

        int trimmedWhilePinned = cache.TrimUnpinnedToFraction(0.0);
        Assert.Equal(1, trimmedWhilePinned);
        Assert.Same(shaderA, handleA.RealObject);
        Assert.Null(handleB.RealObject);
        Assert.Equal(1, cache.Count);

        cache.EvictToBudget(keepAtLeastOne: false);
        Assert.Equal(1, cache.Count);
        Assert.Same(shaderA, handleA.RealObject);

        pinA.Dispose();
        pinA.Dispose();
        Assert.False(cache.IsHandlePinned(handleA));

        int trimmedAfterUnpin = cache.TrimUnpinnedToFraction(0.0);
        Assert.Equal(1, trimmedAfterUnpin);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0L, cache.EstimatedBytes);
        Assert.Null(handleA.RealObject);
    }

    [Fact]
    public async Task ManualAndAdaptiveBudgets_PreserveManualCeilingsScaleWithHostAndEnforceDiskSpillAndGuards()
    {
        var time = new FakeTimeProvider();
        var abundantSensor = new FakeSystemMemorySensor(time)
        {
            TotalPhysicalMemoryBytes = 64L * GiB,
            AvailablePhysicalMemoryBytes = 48L * GiB,
            EffectiveProcessMemoryLimitBytes = 64L * GiB,
            OtherApplicationsMemoryBytes = 8L * GiB,
            SystemMemoryLoadPercent = 20.0,
            GpuBudgetBytes = 16L * GiB,
            GpuUsageBytes = 1L * GiB
        };

        using (var cappedAdaptiveTracker = new MemoryBudgetTracker(MemoryBudgetPolicy.CreateAdaptive(maxTotalMemoryBytes: 128L * MiB)))
        using (var cappedCoordinator = new AdaptiveMemoryCoordinator(cappedAdaptiveTracker, abundantSensor, timeProvider: time))
        {
            var directives = cappedCoordinator.EvaluateAndApplyPressure();
            Assert.Equal(128L * MiB, directives.EffectiveAdaptiveBudgetBytes);
            Assert.Equal(128L * MiB, cappedAdaptiveTracker.EffectiveMaxTotalMemoryBytes);
        }

        using (var uncappedAdaptiveTracker = new MemoryBudgetTracker(MemoryBudgetPolicy.CreateAdaptive()))
        using (var uncappedCoordinator = new AdaptiveMemoryCoordinator(uncappedAdaptiveTracker, abundantSensor, timeProvider: time))
        {
            var directives = uncappedCoordinator.EvaluateAndApplyPressure();
            Assert.Equal(32L * GiB, directives.EffectiveAdaptiveBudgetBytes);
            Assert.Equal(32L * GiB, uncappedAdaptiveTracker.EffectiveMaxTotalMemoryBytes);
        }

        var containerSensor = new FakeSystemMemorySensor(time)
        {
            TotalPhysicalMemoryBytes = 64L * GiB,
            AvailablePhysicalMemoryBytes = 48L * GiB,
            EffectiveProcessMemoryLimitBytes = 2L * GiB,
            ContainerMemoryLimitBytes = 2L * GiB,
            ContainerMemoryUsageBytes = 512L * MiB,
            IsContainerLimitActive = true,
            ProcessWorkingSetBytes = 256L * MiB,
            OtherApplicationsMemoryBytes = 256L * MiB,
            SystemMemoryLoadPercent = 25.0
        };
        using (var containerTracker = new MemoryBudgetTracker(MemoryBudgetPolicy.CreateAdaptive()))
        using (var containerCoordinator = new AdaptiveMemoryCoordinator(containerTracker, containerSensor, timeProvider: time))
        {
            var directives = containerCoordinator.EvaluateAndApplyPressure();
            Assert.Equal(1L * GiB, directives.EffectiveAdaptiveBudgetBytes);
        }

        var gpuPressureSensor = new FakeSystemMemorySensor(time)
        {
            TotalPhysicalMemoryBytes = 64L * GiB,
            AvailablePhysicalMemoryBytes = 48L * GiB,
            EffectiveProcessMemoryLimitBytes = 64L * GiB,
            OtherApplicationsMemoryBytes = 8L * GiB,
            SystemMemoryLoadPercent = 20.0,
            GpuBudgetBytes = 16L * GiB,
            GpuUsageBytes = 15L * GiB
        };
        using (var gpuTracker = new MemoryBudgetTracker(MemoryBudgetPolicy.CreateAdaptive()))
        using (var gpuCoordinator = new AdaptiveMemoryCoordinator(gpuTracker, gpuPressureSensor, timeProvider: time))
        {
            var directives = gpuCoordinator.EvaluateAndApplyPressure();
            Assert.True(directives.EffectiveAdaptiveBudgetBytes < 32L * GiB);
        }

        using (var manualTracker = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxTotalMemoryBytes = 256L * MiB }))
        using (var manualCoordinator = new AdaptiveMemoryCoordinator(manualTracker, abundantSensor, timeProvider: time))
        {
            var directives = manualCoordinator.EvaluateAndApplyPressure();
            Assert.Equal(256L * MiB, directives.EffectiveAdaptiveBudgetBytes);
            Assert.Equal(256L * MiB, manualTracker.EffectiveMaxTotalMemoryBytes);
        }

        var tempDir = Directory.CreateTempSubdirectory("as-mem-spill-");
        bool prevLowMemoryMode = BundleFile.LowMemoryMode;
        long prevThreshold = BundleFile.LowMemoryThreshold;
        string prevCacheDir = BundleFile.CacheDirectory;
        string prevTempDir = BundleFile.TemporaryDirectory;
        var prevDiskOverride = BundleFile.AvailableDiskSpaceOverride;
        try
        {
            BundleFile.LowMemoryMode = true;
            BundleFile.LowMemoryThreshold = 200L * MiB;
            BundleFile.CacheDirectory = string.Empty;
            BundleFile.TemporaryDirectory = tempDir.FullName;
            BundleFile.AvailableDiskSpaceOverride = _ => 10L * GiB;

            using var ambientCacheScope = new BundleFile.CacheDirectoryScope(null);

            byte[] payload = CreateCompressiblePayload(16 * 1024);
            byte[] bundleBytes = BuildSyntheticLz4UnityFsV6Bundle("payload.bin", payload);

            using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
            {
                MaxDecompressionMemoryBytes = 64L * MiB,
                MaxTotalMemoryBytes = 128L * MiB
            });

            tracker.UpdateAdaptiveLimits(null, parallelismScale: 1.0, preferDiskSpill: false);
            using (var ms = new MemoryStream(bundleBytes))
            using (var reader = new FileReader("synthetic_no_spill.bundle", ms))
            using (var inMemoryBundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: false,
                limits: null,
                memoryBudget: tracker))
            {
                Assert.Null(inMemoryBundle.BlocksStream);
                Assert.Equal(payload, ReadAllBytes(Assert.Single(inMemoryBundle.fileList).stream));
            }

            tracker.UpdateAdaptiveLimits(null, parallelismScale: 1.0, preferDiskSpill: true);
            using (var ms = new MemoryStream(bundleBytes))
            using (var reader = new FileReader("synthetic_spill.bundle", ms))
            using (var spilledBundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: false,
                lazyBlockDecompression: false,
                limits: null,
                memoryBudget: tracker))
            {
                Assert.IsType<FileStream>(spilledBundle.BlocksStream);
                Assert.Equal(payload, ReadAllBytes(Assert.Single(spilledBundle.fileList).stream));
            }
        }
        finally
        {
            BundleFile.LowMemoryMode = prevLowMemoryMode;
            BundleFile.LowMemoryThreshold = prevThreshold;
            BundleFile.CacheDirectory = prevCacheDir;
            BundleFile.TemporaryDirectory = prevTempDir;
            BundleFile.AvailableDiskSpaceOverride = prevDiskOverride;
            tempDir.Delete(recursive: true);
        }

        using (var containerStream = new MemoryStream(new byte[100]))
        using (var containerReader = new FileReader("tiny.zip", containerStream))
        {
            var budget = ContainerExtractionBudget.For(containerReader);
            Assert.NotNull(budget);
            budget!.EnsureRoomFor(100L * ContainerExtractionBudget.MaxExpansionRatio, "entry.bin");
            budget.Add(100L * ContainerExtractionBudget.MaxExpansionRatio, "entry.bin");
            Assert.False(budget.IsExhausted);
            Assert.Throws<InvalidDataException>(() => budget.EnsureRoomFor(1, "entry.bin"));
            Assert.True(budget.IsExhausted);
        }

        SafePathGuard.ValidateDecompressionBudget(
            compressedBytes: 2048,
            uncompressedBytesSoFar: 16_384,
            maxUncompressedBytes: MiB,
            maxCompressionRatio: 100.0,
            minBytesForRatioCheck: 4096);
        Assert.Throws<InvalidDataException>(() => SafePathGuard.ValidateDecompressionBudget(
            compressedBytes: 1024,
            uncompressedBytesSoFar: 2L * MiB,
            maxUncompressedBytes: MiB,
            maxCompressionRatio: 100.0,
            minBytesForRatioCheck: 4096));
        Assert.Throws<InvalidDataException>(() => SafePathGuard.ValidateDecompressionBudget(
            compressedBytes: 1024,
            uncompressedBytesSoFar: 512 * 1024,
            maxUncompressedBytes: 10L * MiB,
            maxCompressionRatio: 100.0,
            minBytesForRatioCheck: 4096));
        Assert.Throws<InvalidDataException>(() => SafePathGuard.ValidateDecompressionBudget(
            compressedBytes: 128,
            uncompressedBytesSoFar: 4096,
            maxUncompressedBytes: MiB,
            maxCompressionRatio: 100.0,
            declaredUncompressedBytes: 1024,
            minBytesForRatioCheck: 4096));
        Assert.Throws<InvalidDataException>(() => SafePathGuard.ValidateDecompressionBudget(
            compressedBytes: -1,
            uncompressedBytesSoFar: 4096,
            maxUncompressedBytes: MiB,
            maxCompressionRatio: 100.0,
            minBytesForRatioCheck: 4096));

        using (var guardTracker = new MemoryBudgetTracker(new MemoryBudgetPolicy { MaxTotalMemoryBytes = 16L * MiB }))
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => guardTracker.TryAcquire(-1, MemoryBudgetCategory.Decompression, out _));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await guardTracker.AcquireAsync(-1, MemoryBudgetCategory.Decompression));
            Assert.Throws<ArgumentOutOfRangeException>(() => guardTracker.TryAcquire(100, (MemoryBudgetCategory)999, out _));
            Assert.False(guardTracker.TryAcquire(long.MaxValue, MemoryBudgetCategory.Decompression, out _));
            Assert.Throws<InvalidOperationException>(() => guardTracker.Acquire(long.MaxValue, MemoryBudgetCategory.Decompression));
            Assert.True(guardTracker.TryAcquire(0, MemoryBudgetCategory.Decompression, out var zeroLease));
            Assert.NotNull(zeroLease);
            Assert.Equal(0L, zeroLease!.ReservedBytes);
            zeroLease.Dispose();
            Assert.Equal(0, guardTracker.GetSnapshot().ActiveLeases);

            Assert.Throws<ArgumentOutOfRangeException>(() => guardTracker.UpdateAdaptiveLimits(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => guardTracker.UpdateAdaptiveLimits(null, parallelismScale: double.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => guardTracker.TrimReadBufferPool(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => guardTracker.TryRentBuffer(-1, out _));
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryBudgetPolicy { MaxTotalMemoryBytes = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => new MemoryPressurePolicy { ModerateEnterRatio = 1.0 });
            Assert.Throws<ArgumentException>(() => new MemoryPressurePolicy { ModerateExitRatio = 0.70, ModerateEnterRatio = 0.65 }.Validate());
        }
    }

    private static SerializedFile CreateSyntheticSerializedFile(string fileName, string originalPath)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = fileName;
        sf.originalPath = originalPath;
        sf.fullName = originalPath;
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.m_Types = new List<SerializedType>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader
        {
            m_Version = SerializedFileFormatVersion.LargeFilesSupport
        };
        sf.SetVersion("2022.3.62f3");

        var lockField = typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        lockField!.SetValue(sf, new object());

        var store = new CompactObjectInfoStore(0, sf.m_Types);
        sf.m_Objects = new CompactObjectInfoList(store);
        sf.ObjectInfoDic = new CompactObjectInfoDictionary(store);
        sf.reader = null!;
        return sf;
    }

    private static (AssetHandle Handle, Shader Shader) CreateShaderHandle(SerializedFile sf, long pathId, int blobSize)
    {
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.assetsFile = sf;
        shader.m_PathID = pathId;
        shader.type = ClassIDType.Shader;
        shader.compressedBlob = new byte[blobSize];
        sf.AddObject(shader);

        var handle = new AssetHandle
        {
            SerializedFileName = sf.fileName,
            OriginalPath = sf.originalPath,
            PathID = pathId,
            ByteSize = blobSize,
            Type = ClassIDType.Shader,
            SourceFile = sf,
            RealObject = shader
        };
        handle.UniqueID = AssetHandle.BuildUniqueID(sf, pathId);
        return (handle, shader);
    }

    private static byte[] CreateCompressiblePayload(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(((i / 16) * 19 + (i % 4)) & 0xFF);
        }

        return data;
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        stream.Position = 0;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticLz4UnityFsV6Bundle(string nodePath, byte[] payload)
    {
        byte[] compressedBlock = EncodeLz4(payload);
        byte[] blocksInfo;
        using (var infoStream = new MemoryStream())
        {
            infoStream.Write(new byte[16]);
            WriteInt32BE(infoStream, 1);
            WriteUInt32BE(infoStream, (uint)payload.Length);
            WriteUInt32BE(infoStream, (uint)compressedBlock.Length);
            WriteUInt16BE(infoStream, (ushort)CompressionType.Lz4);
            WriteInt32BE(infoStream, 1);
            WriteInt64BE(infoStream, 0L);
            WriteInt64BE(infoStream, payload.Length);
            WriteUInt32BE(infoStream, 0u);
            WriteNullTerminatedUtf8(infoStream, nodePath);
            blocksInfo = infoStream.ToArray();
        }

        byte[] compressedBlocksInfo = EncodeLz4(blocksInfo);
        var flags = (ArchiveFlags)CompressionType.Lz4 | ArchiveFlags.BlocksAndDirectoryInfoCombined;
        byte[] body = new byte[compressedBlocksInfo.Length + compressedBlock.Length];
        Buffer.BlockCopy(compressedBlocksInfo, 0, body, 0, compressedBlocksInfo.Length);
        Buffer.BlockCopy(compressedBlock, 0, body, compressedBlocksInfo.Length, compressedBlock.Length);

        byte[] probe = BuildUnityFsV6Header(0, (uint)compressedBlocksInfo.Length, (uint)blocksInfo.Length, flags, body);
        return BuildUnityFsV6Header(probe.Length, (uint)compressedBlocksInfo.Length, (uint)blocksInfo.Length, flags, body);
    }

    private static byte[] EncodeLz4(byte[] input)
    {
        var destination = new byte[LZ4Codec.MaximumOutputSize(input.Length)];
        int encoded = LZ4Codec.Encode(input, 0, input.Length, destination, 0, destination.Length, LZ4Level.L00_FAST);
        Assert.True(encoded > 0);
        return destination.AsSpan(0, encoded).ToArray();
    }

    private static byte[] BuildUnityFsV6Header(
        long declaredTotalSize,
        uint compressedBlocksInfoSize,
        uint uncompressedBlocksInfoSize,
        ArchiveFlags flags,
        byte[] body)
    {
        using var ms = new MemoryStream();
        WriteNullTerminatedUtf8(ms, "UnityFS");
        WriteUInt32BE(ms, 6u);
        WriteNullTerminatedUtf8(ms, "5.x.x");
        WriteNullTerminatedUtf8(ms, "2021.3.16f1");
        WriteInt64BE(ms, declaredTotalSize);
        WriteUInt32BE(ms, compressedBlocksInfoSize);
        WriteUInt32BE(ms, uncompressedBlocksInfoSize);
        WriteUInt32BE(ms, (uint)flags);
        ms.Write(body, 0, body.Length);
        return ms.ToArray();
    }

    private static void WriteNullTerminatedUtf8(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        stream.Write(bytes, 0, bytes.Length);
        stream.WriteByte(0);
    }

    private static void WriteUInt16BE(Stream stream, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteInt32BE(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt32BE(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteInt64BE(Stream stream, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        stream.Write(buf);
    }
}
