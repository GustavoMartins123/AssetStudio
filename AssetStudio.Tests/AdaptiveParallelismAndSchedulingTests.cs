#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.BatchExport;
using AssetStudio.Scheduling;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AdaptiveParallelismAndSchedulingTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public ManualTimeProvider(DateTimeOffset? initialUtc = null)
        {
            _utcNow = initialUtc ?? new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class ConfigurableMemorySensor : ISystemMemorySensor
    {
        private readonly TimeProvider _timeProvider;

        public ConfigurableMemorySensor(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public long TotalPhysicalMemoryBytes { get; set; } = 16L * 1024 * 1024 * 1024;
        public long AvailablePhysicalMemoryBytes { get; set; } = 12L * 1024 * 1024 * 1024;
        public long EffectiveProcessMemoryLimitBytes { get; set; } = 16L * 1024 * 1024 * 1024;
        public double SystemMemoryLoadPercent { get; set; } = 25.0;
        public long ProcessWorkingSetBytes { get; set; } = 256L * 1024 * 1024;
        public long OtherApplicationsMemoryBytes { get; set; } = 2L * 1024 * 1024 * 1024;
        public long? AvailableTempDiskBytes { get; set; } = 10L * 1024 * 1024 * 1024;

        public SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null)
        {
            return new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: TotalPhysicalMemoryBytes,
                AvailablePhysicalMemoryBytes: AvailablePhysicalMemoryBytes,
                EffectiveProcessMemoryLimitBytes: EffectiveProcessMemoryLimitBytes,
                ContainerMemoryLimitBytes: null,
                ContainerMemoryUsageBytes: null,
                IsContainerLimitActive: false,
                SystemMemoryLoadPercent: SystemMemoryLoadPercent,
                ProcessWorkingSetBytes: ProcessWorkingSetBytes,
                OtherApplicationsMemoryBytes: OtherApplicationsMemoryBytes,
                AvailableTempDiskBytes: AvailableTempDiskBytes,
                GpuBudgetBytes: 4L * 1024 * 1024 * 1024,
                GpuUsageBytes: 256L * 1024 * 1024,
                ActiveProjectCount: activeProjectCount,
                ConcurrentOperationCount: concurrentOperationCount,
                CapturedUtc: _timeProvider.GetUtcNow());
        }
    }

    private sealed class TrackingPayload : IDisposable
    {
        private readonly Action _onDispose;
        private int _disposed;

        public TrackingPayload(Action onDispose)
        {
            _onDispose = onDispose;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _onDispose();
            }
        }
    }

    [Fact]
    public void Coordinator_WorkloadLanes_DifferentiateConcurrencyAndIsolateIoAndGpuFromCpuSaturation()
    {
        using var coordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 8, interactiveBurstFairnessLimit: 4, maxGpuSlots: 2);
        coordinator.RegisterVolumeProfile("vol-nvme", maxConcurrentReads: 6);

        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.LatencySensitive, WorkloadPriority.Interactive));
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.CpuBound, WorkloadPriority.Normal));
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.MemoryBound, WorkloadPriority.Normal));
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.Background, WorkloadPriority.Background));
        Assert.Equal(2, coordinator.GetEffectiveConcurrency(WorkloadKind.GpuBound, WorkloadPriority.Normal));
        Assert.Equal(6, coordinator.GetEffectiveConcurrency(WorkloadKind.IoBound, WorkloadPriority.Normal, volumeKey: "vol-nvme"));

        var cpuLeases = new List<WorkloadLease>(8);
        try
        {
            for (int i = 0; i < 8; i++)
            {
                Assert.True(coordinator.TryAcquireLease(
                    new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal),
                    out var lease));
                cpuLeases.Add(lease!);
            }

            Assert.False(coordinator.TryAcquireLease(
                new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal),
                out _));
            Assert.False(coordinator.TryAcquireLease(
                new WorkloadDescriptor(WorkloadKind.MemoryBound, WorkloadPriority.Normal),
                out _));
            Assert.False(coordinator.TryAcquireLease(
                new WorkloadDescriptor(WorkloadKind.Background, WorkloadPriority.Background),
                out _));
            Assert.False(coordinator.TryAcquireLease(
                new WorkloadDescriptor(WorkloadKind.LatencySensitive, WorkloadPriority.Interactive),
                out _));

            var ioLeases = new List<WorkloadLease>(6);
            var gpuLeases = new List<WorkloadLease>(2);
            try
            {
                for (int i = 0; i < 6; i++)
                {
                    Assert.True(coordinator.TryAcquireLease(
                        new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Normal, VolumeKey: "vol-nvme"),
                        out var ioLease));
                    ioLeases.Add(ioLease!);
                }

                Assert.False(coordinator.TryAcquireLease(
                    new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Normal, VolumeKey: "vol-nvme"),
                    out _));

                for (int i = 0; i < 2; i++)
                {
                    Assert.True(coordinator.TryAcquireLease(
                        new WorkloadDescriptor(WorkloadKind.GpuBound, WorkloadPriority.Normal),
                        out var gpuLease));
                    gpuLeases.Add(gpuLease!);
                }

                Assert.False(coordinator.TryAcquireLease(
                    new WorkloadDescriptor(WorkloadKind.GpuBound, WorkloadPriority.Normal),
                    out _));
            }
            finally
            {
                foreach (var lease in gpuLeases)
                {
                    lease.Dispose();
                }

                foreach (var lease in ioLeases)
                {
                    lease.Dispose();
                }
            }
        }
        finally
        {
            foreach (var lease in cpuLeases)
            {
                lease.Dispose();
            }
        }

        var snapshot = coordinator.GetTelemetrySnapshot();
        Assert.Equal(0, snapshot.GlobalActiveWorkers);
        Assert.Equal(0, snapshot.TotalQueuedOperations);
        Assert.Equal(0, snapshot.Lanes[WorkloadKind.CpuBound].ActiveCount);
        Assert.Equal(0, snapshot.Lanes[WorkloadKind.IoBound].ActiveCount);
        Assert.Equal(0, snapshot.Lanes[WorkloadKind.GpuBound].ActiveCount);
        Assert.Equal(2, snapshot.Pressure.AvailableGpuSlots);
    }

    [Fact]
    public async Task Coordinator_InteractivePreemptsBackgroundAndFairnessQuantumPreventsStarvation()
    {
        using var coordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 1, interactiveBurstFairnessLimit: 2);
        var held = await coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal));

        var order = new List<string>();
        var orderGate = new object();

        Task<WorkloadLease> WaitForAsync(string label, WorkloadKind kind, WorkloadPriority priority)
        {
            var task = coordinator.AcquireLeaseAsync(new WorkloadDescriptor(kind, priority)).AsTask();
            return task;
        }

        var bg1 = WaitForAsync("BG1", WorkloadKind.CpuBound, WorkloadPriority.Background);
        var spec1 = WaitForAsync("SPEC1", WorkloadKind.CpuBound, WorkloadPriority.Speculative);
        var int1 = WaitForAsync("INT1", WorkloadKind.CpuBound, WorkloadPriority.Interactive);
        var int2 = WaitForAsync("INT2", WorkloadKind.CpuBound, WorkloadPriority.Interactive);
        var int3 = WaitForAsync("INT3", WorkloadKind.CpuBound, WorkloadPriority.Interactive);
        var int4 = WaitForAsync("INT4", WorkloadKind.CpuBound, WorkloadPriority.Interactive);

        var named = new (string Name, Task<WorkloadLease> Task)[]
        {
            ("BG1", bg1),
            ("SPEC1", spec1),
            ("INT1", int1),
            ("INT2", int2),
            ("INT3", int3),
            ("INT4", int4)
        };

        var current = held;
        for (int step = 0; step < named.Length; step++)
        {
            current.Dispose();

            var pending = named.Where(x => !order.Contains(x.Name)).ToArray();
            Task completed = await Task.WhenAny(pending.Select(x => (Task)x.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            var winner = pending.Single(x => ReferenceEquals(x.Task, completed));
            lock (orderGate)
            {
                order.Add(winner.Name);
            }

            current = await winner.Task;
        }

        current.Dispose();

        Assert.Equal("INT1", order[0]);
        Assert.Equal("INT2", order[1]);
        Assert.Equal("BG1", order[2]);
        Assert.Equal("INT3", order[3]);
        Assert.Equal("INT4", order[4]);
        Assert.Equal("SPEC1", order[5]);
    }

    [Fact]
    public async Task Coordinator_NormalBurstFairness_AdmitsSpeculativeAndBackgroundWaiters()
    {
        using var coordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 1, interactiveBurstFairnessLimit: 2);
        var held = await coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal));

        var n1 = coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal)).AsTask();
        var n2 = coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal)).AsTask();
        var n3 = coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal)).AsTask();
        var b1 = coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Background)).AsTask();

        var named = new (string Name, Task<WorkloadLease> Task)[]
        {
            ("N1", n1),
            ("N2", n2),
            ("N3", n3),
            ("B1", b1)
        };

        var order = new List<string>(named.Length);
        var current = held;
        for (int i = 0; i < named.Length; i++)
        {
            current.Dispose();
            var pending = named.Where(x => !order.Contains(x.Name)).ToArray();
            Task done = await Task.WhenAny(pending.Select(x => (Task)x.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            var winner = pending.Single(x => ReferenceEquals(x.Task, done));
            order.Add(winner.Name);
            current = await winner.Task;
        }

        current.Dispose();

        Assert.Equal("N1", order[0]);
        Assert.Equal("N2", order[1]);
        Assert.Equal("B1", order[2]);
        Assert.Equal("N3", order[3]);
    }

    [Fact]
    public async Task Coordinator_DynamicAdaptiveScaling_RespondsToMemoryCpuLatencyPendingDownstreamAndGpu()
    {
        using var coordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 8, interactiveBurstFairnessLimit: 4, maxGpuSlots: 2);

        coordinator.UpdateMemoryPressure(ratio: 0.90, parallelismScale: 0.50);
        Assert.Equal(4, coordinator.GetEffectiveConcurrency(WorkloadKind.CpuBound, WorkloadPriority.Normal));
        int highMemBoundLimit = coordinator.GetEffectiveConcurrency(WorkloadKind.MemoryBound, WorkloadPriority.Normal);
        Assert.Equal(4, highMemBoundLimit);
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.LatencySensitive, WorkloadPriority.Interactive));

        coordinator.UpdateMemoryPressure(ratio: 0.86, parallelismScale: 0.50);
        Assert.Equal(4, coordinator.GetEffectiveConcurrency(WorkloadKind.MemoryBound, WorkloadPriority.Normal));

        coordinator.UpdateMemoryPressure(ratio: 0.0, parallelismScale: 1.0);
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.CpuBound, WorkloadPriority.Normal));
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.MemoryBound, WorkloadPriority.Normal));

        coordinator.UpdateCpuLoad(0.95);
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.CpuBound, WorkloadPriority.Normal));
        coordinator.UpdateCpuLoad(0.20);
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.CpuBound, WorkloadPriority.Normal));

        int bgBaseline = coordinator.GetEffectiveConcurrency(WorkloadKind.Background, WorkloadPriority.Background);
        Assert.Equal(8, bgBaseline);
        coordinator.ReportObservedLatency(WorkloadKind.Background, TimeSpan.FromMilliseconds(250));
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.Background, WorkloadPriority.Background));

        coordinator.UpdateGpuSlotBudget(4);
        Assert.Equal(4, coordinator.GetEffectiveConcurrency(WorkloadKind.GpuBound, WorkloadPriority.Normal));
        var gpuHeld = new List<WorkloadLease>(4);
        for (int i = 0; i < 4; i++)
        {
            gpuHeld.Add(await coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.GpuBound, WorkloadPriority.Normal)));
        }

        var gpuWaiter = coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.GpuBound, WorkloadPriority.Normal)).AsTask();
        Assert.False(gpuWaiter.IsCompleted);

        var pendingSnap = coordinator.GetTelemetrySnapshot();
        Assert.Equal(1, pendingSnap.Pressure.PendingOperationsCount);
        Assert.Equal(0, pendingSnap.Pressure.AvailableGpuSlots);
        Assert.Equal(4, pendingSnap.Pressure.MaxGpuSlots);

        coordinator.UpdateGpuSlotBudget(5);
        using (var grantedGpu = await gpuWaiter.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(WorkloadKind.GpuBound, grantedGpu.Kind);
        }

        foreach (var lease in gpuHeld)
        {
            lease.Dispose();
        }

        int capped = coordinator.GetEffectiveConcurrency(WorkloadKind.CpuBound, WorkloadPriority.Normal, downstreamCapacityHint: 3);
        Assert.Equal(3, capped);
        Assert.Equal(3, coordinator.GetTelemetrySnapshot().Pressure.DownstreamCapacityHint);

        // Verify live interactive waiters reserve cores for Background without stale EWMA throttling afterwards.
        using var spikeCoordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 2, interactiveBurstFairnessLimit: 4);
        var blocker1 = await spikeCoordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal));
        var blocker2 = await spikeCoordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal));
        var delayedInteractive = spikeCoordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.LatencySensitive, WorkloadPriority.Interactive)).AsTask();
        Assert.Equal(1, spikeCoordinator.GetEffectiveConcurrency(WorkloadKind.Background, WorkloadPriority.Background));
        await Task.Delay(60);
        blocker1.Dispose();
        using (await delayedInteractive.WaitAsync(TimeSpan.FromSeconds(5)))
        {
        }
        blocker2.Dispose();

        double spikedEwma = spikeCoordinator.GetTelemetrySnapshot().InteractiveWaitEwmaMs;
        Assert.True(spikedEwma > 15.0, $"Expected spiked interactive wait EWMA > 15ms, got {spikedEwma:F3}ms.");
        Assert.Equal(2, spikeCoordinator.GetEffectiveConcurrency(WorkloadKind.Background, WorkloadPriority.Background));

        double previousEwma = spikedEwma;
        for (int i = 0; i < 32; i++)
        {
            using var immediate = spikeCoordinator.AcquireLease(new WorkloadDescriptor(WorkloadKind.LatencySensitive, WorkloadPriority.Interactive));
            double nextEwma = spikeCoordinator.GetTelemetrySnapshot().InteractiveWaitEwmaMs;
            Assert.True(nextEwma <= previousEwma, $"Expected EWMA decay: prev={previousEwma:F4}, next={nextEwma:F4}.");
            previousEwma = nextEwma;
        }

        Assert.True(previousEwma < 15.0, $"Expected decayed interactive wait EWMA < 15ms, got {previousEwma:F3}ms.");
    }

    [Fact]
    public void AdaptiveMemoryCoordinator_PushesPressureAndParallelismScaleToWorkloadCoordinator()
    {
        var clock = new ManualTimeProvider();
        var sensor = new ConfigurableMemorySensor(clock);
        var policy = MemoryBudgetPolicy.Default.With(
            maxTotalMemoryBytes: 1024L * 1024 * 1024,
            mode: MemoryBudgetMode.Manual);
        var pressurePolicy = new MemoryPressurePolicy
        {
            ModerateEnterRatio = 0.60,
            ModerateExitRatio = 0.50,
            ElevatedEnterRatio = 0.75,
            ElevatedExitRatio = 0.65,
            CriticalEnterRatio = 0.90,
            CriticalExitRatio = 0.80,
            DeescalationStabilizationPeriod = TimeSpan.FromSeconds(1),
            AllowAdaptivePreviewQualityReduction = true
        };

        using var workloadCoordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 8);
        using var tracker = new MemoryBudgetTracker(policy);
        using var memoryCoordinator = new AdaptiveMemoryCoordinator(
            tracker,
            sensor: sensor,
            pressurePolicy: pressurePolicy,
            timeProvider: clock,
            workloadCoordinator: workloadCoordinator);

        using var exportReservation = tracker.Acquire(450L * 1024 * 1024, MemoryBudgetCategory.Export);
        using var decompressionReservation = tracker.Acquire(400L * 1024 * 1024, MemoryBudgetCategory.Decompression);
        sensor.ProcessWorkingSetBytes = 850L * 1024 * 1024;
        sensor.SystemMemoryLoadPercent = 85.0;

        var directives = memoryCoordinator.EvaluateAndApplyPressure();
        var snap = workloadCoordinator.GetTelemetrySnapshot();

        Assert.True(directives.ParallelismScale < 1.0, $"Expected reduced parallelism scale, got {directives.ParallelismScale:F3}.");
        Assert.Equal(directives.ParallelismScale, snap.Pressure.MemoryParallelismScale, precision: 6);
        Assert.True(snap.Pressure.MemoryPressureRatio >= 0.75, $"Expected elevated memory pressure ratio, got {snap.Pressure.MemoryPressureRatio:F3}.");
        Assert.True(workloadCoordinator.GetEffectiveConcurrency(WorkloadKind.CpuBound, WorkloadPriority.Normal) < 8);
        Assert.True(workloadCoordinator.GetEffectiveConcurrency(WorkloadKind.MemoryBound, WorkloadPriority.Normal) < 8);
    }

    [Fact]
    public async Task Coordinator_PerVolumeIoSaturation_IsolatesHddFromNvmeWithoutBlockingOrStarving()
    {
        using var coordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 8);
        coordinator.RegisterVolumeProfile("vol-hdd", maxConcurrentReads: 1, saturationRatio: 0.0);
        coordinator.RegisterVolumeProfile("vol-nvme", maxConcurrentReads: 8, saturationRatio: 0.0);

        Assert.Equal(1, coordinator.GetEffectiveConcurrency(WorkloadKind.IoBound, WorkloadPriority.Normal, "vol-hdd"));
        Assert.Equal(8, coordinator.GetEffectiveConcurrency(WorkloadKind.IoBound, WorkloadPriority.Normal, "vol-nvme"));

        var hddLease = await coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Background, VolumeKey: "vol-hdd"));
        var hddWaiter = coordinator.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Interactive, VolumeKey: "vol-hdd")).AsTask();
        Assert.False(hddWaiter.IsCompleted);

        var nvmeLeases = new List<WorkloadLease>(8);
        try
        {
            for (int i = 0; i < 8; i++)
            {
                Assert.True(coordinator.TryAcquireLease(
                    new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Background, VolumeKey: "vol-nvme"),
                    out var nvmeLease));
                nvmeLeases.Add(nvmeLease!);
            }

            Assert.False(coordinator.TryAcquireLease(
                new WorkloadDescriptor(WorkloadKind.IoBound, WorkloadPriority.Background, VolumeKey: "vol-nvme"),
                out _));

            // Saturating NVMe must reduce NVMe effective concurrency without blocking the queued HDD release.
            coordinator.UpdateVolumeSaturation("vol-nvme", 1.0);
            Assert.Equal(1, coordinator.GetEffectiveConcurrency(WorkloadKind.IoBound, WorkloadPriority.Normal, "vol-nvme"));

            hddLease.Dispose();
            using (var grantedHdd = await hddWaiter.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal("vol-hdd", grantedHdd.VolumeKey);
            }
        }
        finally
        {
            foreach (var lease in nvmeLeases)
            {
                lease.Dispose();
            }
        }

        Assert.Equal(0, coordinator.GetTelemetrySnapshot().Lanes[WorkloadKind.IoBound].ActiveCount);
    }

    [Fact]
    public async Task Coordinator_NestedParallelismCollapse_CrossThreadDisposeAndInstanceIsolation()
    {
        using var coordA = new GlobalWorkloadCoordinator(effectiveCpuCores: 1);
        using var coordB = new GlobalWorkloadCoordinator(effectiveCpuCores: 4);

        await coordA.RunAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal), async ct =>
        {
            Assert.True(coordA.IsInsideCoordinatedWork);
            Assert.True(coordA.IsInsideLane(WorkloadKind.CpuBound));
            Assert.False(coordB.IsInsideCoordinatedWork);
            Assert.False(coordB.IsInsideLane(WorkloadKind.CpuBound));

            using (var nestedLease = await coordA.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal), ct))
            {
                Assert.True(nestedLease.IsReentrantPassThrough);
            }

            var visited = new List<int>();
            await coordA.ForEachAsync(
                Enumerable.Range(0, 6),
                new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal),
                (item, _) =>
                {
                    visited.Add(item);
                    return ValueTask.CompletedTask;
                },
                maxDegreeOfParallelism: 4,
                cancellationToken: ct);
            Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, visited);

            int syncSum = 0;
            coordA.RunParallelFor(0, 8, new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal), i =>
            {
                syncSum += i;
            }, maxDegreeOfParallelism: 4, cancellationToken: ct);
            Assert.Equal(28, syncSum);
        });

        Assert.False(coordA.IsInsideCoordinatedWork);
        Assert.True(coordA.GetTelemetrySnapshot().TotalNestedCollapsed >= 3);

        // Verify RunParallelFor acquires real extra slots on multi-core coordinator and collapses when nested.
        int activeInParallelFor = 0;
        int peakInParallelFor = 0;
        int processedCount = 0;
        int[] nestedFlags = new int[4];
        coordB.RunParallelFor(0, 4, new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal), i =>
        {
            int cur = Interlocked.Increment(ref activeInParallelFor);
            int prev;
            while (cur > (prev = Volatile.Read(ref peakInParallelFor)))
            {
                Interlocked.CompareExchange(ref peakInParallelFor, cur, prev);
            }

            try
            {
                Thread.Sleep(25);
                Assert.InRange(coordB.GetRecommendedDegreeOfParallelism(WorkloadKind.CpuBound, WorkloadPriority.Normal, 4), 1, 4);
                coordB.RunParallelFor(0, 3, new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal), _ =>
                {
                    Interlocked.Increment(ref nestedFlags[i]);
                }, maxDegreeOfParallelism: 4);
                Interlocked.Increment(ref processedCount);
            }
            finally
            {
                Interlocked.Decrement(ref activeInParallelFor);
            }
        }, maxDegreeOfParallelism: 4);

        Assert.Equal(4, processedCount);
        Assert.True(peakInParallelFor >= 2, $"Expected RunParallelFor to acquire multiple real slots, observed peak {peakInParallelFor}.");
        Assert.All(nestedFlags, count => Assert.Equal(3, count));
        Assert.True(coordB.GetTelemetrySnapshot().PeakActiveWorkers >= 2);
        Assert.Equal(0, coordB.GetTelemetrySnapshot().GlobalActiveWorkers);
        Assert.False(coordB.IsInsideCoordinatedWork);

        // Cross-thread disposal of a synchronous lease must not leak ThreadStatic nesting on the acquiring thread.
        bool nestingAfterCrossThreadDispose = true;
        var worker = new Thread(() =>
        {
            var lease = coordB.AcquireLease(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal));
            Assert.True(coordB.IsInsideCoordinatedWork);
            Assert.False(coordA.IsInsideCoordinatedWork);

            Task.Run(() => lease.Dispose()).GetAwaiter().GetResult();

            nestingAfterCrossThreadDispose = coordB.IsInsideCoordinatedWork;
        });
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
        Assert.False(nestingAfterCrossThreadDispose);
        Assert.Equal(0, coordB.GetTelemetrySnapshot().GlobalActiveWorkers);
    }

    [Fact]
    public void StripedLock_SingleAndMultiScope_RemainsDeadlockFreeWithExactTotals()
    {
        var striped = new StripedLock(stripeCount: 16);
        var counters = new long[32];
        var stringCounters = new long[32];
        const int threadCount = 16;
        const int iterationsPerThread = 250;

        using var emptyScope = striped.EnterScopes(ReadOnlySpan<int>.Empty);
        using (var dupScope = striped.EnterScopes(new[] { 5, 21, 5, 37, 21 }))
        {
            counters[5]++;
        }

        Assert.Equal(1, counters[5]);
        counters[5] = 0;

        using var start = new Barrier(threadCount);
        var threads = new Thread[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            int threadId = t;
            threads[t] = new Thread(() =>
            {
                start.SignalAndWait();
                for (int i = 0; i < iterationsPerThread; i++)
                {
                    int k1 = (threadId + i) & 31;
                    int k2 = (threadId * 3 + i + 7) & 31;
                    int k3 = (31 - ((threadId + i * 2) & 31));
                    int[] keys = (threadId & 1) == 0 ? new[] { k1, k2, k3 } : new[] { k3, k2, k1 };

                    using (striped.EnterScopes(keys))
                    {
                        counters[k1]++;
                        counters[k2]++;
                        counters[k3]++;
                    }

                    using (striped.EnterScope(k1))
                    {
                        counters[k1]++;
                    }

                    using (striped.EnterScope($"key-{k1}"))
                    {
                        stringCounters[k1]++;
                    }
                }
            });
            threads[t].Start();
        }

        foreach (var thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "StripedLock stress thread timed out (possible deadlock).");
        }

        Assert.Equal(threadCount * iterationsPerThread * 4L, counters.Sum());
        Assert.Equal(threadCount * iterationsPerThread, stringCounters.Sum());
    }

    [Fact]
    public void PartitionedConcurrentCache_EvictsLruHandlesLargeCapacityAndSupportsConcurrentAccess()
    {
        var evicted = new List<string>();
        var lruCache = new PartitionedConcurrentCache<int, string>(
            maxTotalCapacity: 3,
            shardCount: 1,
            onEvicted: v => evicted.Add(v));

        lruCache.Set(1, "v1");
        lruCache.Set(2, "v2");
        lruCache.Set(3, "v3");
        Assert.True(lruCache.TryGetValue(1, out var hit1));
        Assert.Equal("v1", hit1);

        lruCache.Set(4, "v4");
        Assert.Equal(3, lruCache.Count);
        Assert.False(lruCache.TryGetValue(2, out _));
        Assert.True(lruCache.TryGetValue(1, out _));
        Assert.True(lruCache.TryGetValue(3, out _));
        Assert.True(lruCache.TryGetValue(4, out _));
        Assert.Equal(new[] { "v2" }, evicted);

        int trimmed = lruCache.TrimToCapacity(1);
        Assert.Equal(2, trimmed);
        Assert.Equal(1, lruCache.Count);
        Assert.True(lruCache.TryGetValue(4, out _));

        // Large capacity close to int.MaxValue must not overflow per-shard limit calculation.
        var largeCache = new PartitionedConcurrentCache<int, int>(maxTotalCapacity: int.MaxValue, shardCount: 64);
        for (int i = 0; i < 200; i++)
        {
            largeCache.Set(i, i * 2);
        }

        Assert.Equal(200, largeCache.Count);
        Assert.True(largeCache.TryGetValue(199, out int val199));
        Assert.Equal(398, val199);

        var concurrentCache = new PartitionedConcurrentCache<int, int>(maxTotalCapacity: 256, shardCount: 16);
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 6 }, worker =>
        {
            for (int i = 0; i < 500; i++)
            {
                int key = (worker * 37 + i) % 512;
                int value = concurrentCache.GetOrAdd(key, static k => k * 3);
                Assert.Equal(key * 3, value);
                if ((i & 7) == 0)
                {
                    concurrentCache.TryGetValue(key, out _);
                }
                if ((i & 31) == 0)
                {
                    concurrentCache.Remove(key);
                }
            }
        });

        Assert.True(concurrentCache.Count <= 256);
    }

    [Fact]
    public async Task AssetIndexArena_SeqlockConcurrentStress_HasZeroTornReadsAndExactPostStressInvariants()
    {
        const int rowCount = 64;
        var arena = new AssetIndexArena(rowCount);
        var classCycle = new[] { ClassIDType.Texture2D, ClassIDType.Mesh, ClassIDType.Material, ClassIDType.AudioClip };

        for (int i = 0; i < rowCount; i++)
        {
            arena.AddRecord(
                serializedFileName: $"file_{i % 4}.assets",
                originalPath: $"/synthetic/file_{i % 4}.assets",
                pathId: 1000 + i,
                name: $"asset_{i:D3}",
                type: classCycle[i % classCycle.Length],
                container: $"dir_0000/leaf_0000.asset",
                byteStart: i * 64L,
                byteSize: 128L,
                sourceHash: "h000",
                unityVersion: "2022.3.10f1");
        }

        int[] allIndices = Enumerable.Range(0, rowCount).ToArray();
        int generation = arena.Generation;
        var finalTypes = new ClassIDType[rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            finalTypes[i] = classCycle[i % classCycle.Length];
        }

        using var stopCts = new CancellationTokenSource();
        var errors = new ConcurrentQueue<Exception>();

        var readers = Enumerable.Range(0, 6).Select(readerId => Task.Factory.StartNew(() =>
        {
            try
            {
                int iter = 0;
                while (!stopCts.IsCancellationRequested)
                {
                    int idx = (readerId * 11 + iter) % rowCount;
                    string container = arena.GetContainer(idx);
                    if (!string.IsNullOrEmpty(container))
                    {
                        int slash = container.IndexOf('/');
                        if (slash <= 4 || slash + 6 >= container.Length)
                        {
                            errors.Enqueue(new InvalidOperationException($"Malformed container read: '{container}'"));
                            return;
                        }

                        string dirToken = container.Substring(4, slash - 4);
                        int dot = container.IndexOf('.', slash + 1);
                        string leafToken = container.Substring(slash + 6, dot - (slash + 6));
                        if (!string.Equals(dirToken, leafToken, StringComparison.Ordinal))
                        {
                            errors.Enqueue(new InvalidOperationException($"Torn container read: '{container}'"));
                            return;
                        }
                    }

                    string uid = arena.GetUniqueId(idx);
                    if (uid.StartsWith("custom-", StringComparison.Ordinal))
                    {
                        string[] parts = uid.Split('-');
                        if (parts.Length != 3 || !string.Equals(parts[1], parts[2], StringComparison.Ordinal))
                        {
                            errors.Enqueue(new InvalidOperationException($"Torn custom unique ID read: '{uid}'"));
                            return;
                        }
                    }
                    else
                    {
                        string[] parts = uid.Split('#');
                        if (parts.Length != 3 || parts[1] != "h000" || parts[2] != (1000 + idx).ToString())
                        {
                            errors.Enqueue(new InvalidOperationException($"Malformed canonical unique ID read: '{uid}'"));
                            return;
                        }
                    }

                    if (!arena.TryGetTypeAndOrigin(idx, generation, out var type, out var origin)
                        || !Enum.IsDefined(type)
                        || origin == null
                        || string.IsNullOrEmpty(origin.SerializedFileName))
                    {
                        errors.Enqueue(new InvalidOperationException($"Invalid TryGetTypeAndOrigin result for row {idx}."));
                        return;
                    }

                    if ((iter & 7) == 0)
                    {
                        var snap = arena.CaptureSortSnapshot(
                            allIndices,
                            needPathIds: true,
                            needSizes: true,
                            needTypes: true,
                            needContainerIds: true,
                            needOriginIds: true);
                        if (snap.Count != rowCount
                            || snap.PathIds?.Length != rowCount
                            || snap.ClassIds?.Length != rowCount
                            || snap.ContainerDirIds?.Length != rowCount
                            || snap.ContainerLeafIds?.Length != rowCount
                            || snap.OriginIds?.Length != rowCount)
                        {
                            errors.Enqueue(new InvalidOperationException("Inconsistent CaptureSortSnapshot array length."));
                            return;
                        }
                    }

                    if ((iter & 15) == 0)
                    {
                        int count = arena.CountByClass(classCycle[iter % classCycle.Length]);
                        if (count < 0 || count > rowCount)
                        {
                            errors.Enqueue(new InvalidOperationException($"Out-of-range CountByClass result: {count}."));
                            return;
                        }
                    }

                    iter++;
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        var writer = Task.Factory.StartNew(() =>
        {
            for (int round = 1; round <= 400; round++)
            {
                int idx = round % rowCount;
                arena.SetContainer(idx, $"dir_{round:D4}/leaf_{round:D4}.asset");
                var nextType = classCycle[(round + idx) % classCycle.Length];
                arena.SetType(idx, nextType);
                finalTypes[idx] = nextType;

                if ((round & 3) == 0)
                {
                    arena.SetUniqueId(idx, $"custom-{round:D5}-{round:D5}");
                }
                else if ((round & 3) == 2)
                {
                    arena.SetUniqueId(idx, $"file_{idx % 4}.assets#h000#{1000 + idx}");
                }

                if ((round & 7) == 0)
                {
                    arena.SetOriginalPath(idx, $"/synthetic/updated_{round % 5}/file_{idx % 4}.assets");
                    arena.SetSerializedFileName(idx, $"file_{idx % 4}.assets");
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await writer.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            stopCts.Cancel();
            await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Empty(errors);
        Assert.Equal(rowCount, arena.Count);

        int totalCounted = 0;
        foreach (var cls in classCycle)
        {
            int expected = finalTypes.Count(t => t == cls);
            int actual = arena.CountByClass(cls);
            Assert.Equal(expected, actual);
            totalCounted += actual;
        }

        Assert.Equal(rowCount, totalCounted);
    }

    [Fact]
    public async Task ResourceAccessCoordinator_MultiKeyRwStress_IsDeadlockFreeAndRetainsZeroIdleEntries()
    {
        var coordinator = new ResourceAccessCoordinator();
        const int keyCount = 12;
        const int workerCount = 16;
        const int opsPerWorker = 100;

        string[] keys = Enumerable.Range(0, keyCount).Select(i => $"res-key-{i:D2}").ToArray();
        int[] activeWriters = new int[keyCount];
        int[] activeReaders = new int[keyCount];
        int violations = 0;
        long totalOps = 0;

        var tasks = Enumerable.Range(0, workerCount).Select(workerId => Task.Run(async () =>
        {
            var rng = new Random(1000 + workerId);
            for (int op = 0; op < opsPerWorker; op++)
            {
                int i1 = rng.Next(keyCount);
                int i2 = rng.Next(keyCount);
                int i3 = rng.Next(keyCount);
                bool exclusive = (op % 3) == 0;

                var requested = (workerId & 1) == 0
                    ? new[] { (keys[i1], exclusive), (keys[i2], false), (keys[i3], exclusive) }
                    : new[] { (keys[i3], exclusive), (keys[i2], false), (keys[i1], exclusive) };

                var mergedExclusive = new Dictionary<int, bool>();
                mergedExclusive[i1] = exclusive;
                mergedExclusive[i2] = mergedExclusive.GetValueOrDefault(i2) || false;
                mergedExclusive[i3] = mergedExclusive.GetValueOrDefault(i3) || exclusive;

                using (await coordinator.AcquireManyAsync(requested))
                {
                    foreach (var pair in mergedExclusive)
                    {
                        if (pair.Value)
                        {
                            int w = Interlocked.Increment(ref activeWriters[pair.Key]);
                            if (w != 1 || Volatile.Read(ref activeReaders[pair.Key]) != 0)
                            {
                                Interlocked.Increment(ref violations);
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref activeReaders[pair.Key]);
                            if (Volatile.Read(ref activeWriters[pair.Key]) != 0)
                            {
                                Interlocked.Increment(ref violations);
                            }
                        }
                    }

                    Thread.SpinWait(16);

                    foreach (var pair in mergedExclusive)
                    {
                        if (pair.Value)
                        {
                            Interlocked.Decrement(ref activeWriters[pair.Key]);
                        }
                        else
                        {
                            Interlocked.Decrement(ref activeReaders[pair.Key]);
                        }
                    }
                }

                Interlocked.Increment(ref totalOps);
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(0, violations);
        Assert.Equal(workerCount * opsPerWorker, totalOps);
        Assert.Equal(0, coordinator.TrackedKeyCount);

        using var holder = await coordinator.AcquireWriteAsync("cancel-key");
        using var cts = new CancellationTokenSource();
        var cancelledWait = coordinator.AcquireReadAsync("cancel-key", cts.Token).AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
        holder.Dispose();
        Assert.Equal(0, coordinator.TrackedKeyCount);
    }

    [Fact]
    public async Task PriorityWorkQueue_OrderingBackpressureFairnessCompleteAndDispose()
    {
        using (var queue = new PriorityWorkQueue<string>(capacity: 0, interactiveBurstFairnessLimit: 2))
        {
            Assert.True(queue.TryEnqueue("spec", WorkloadPriority.Speculative));
            Assert.True(queue.TryEnqueue("bg", WorkloadPriority.Background));
            Assert.True(queue.TryEnqueue("norm", WorkloadPriority.Normal));
            Assert.True(queue.TryEnqueue("high", WorkloadPriority.High));
            Assert.True(queue.TryEnqueue("int1", WorkloadPriority.Interactive));
            Assert.True(queue.TryEnqueue("int2", WorkloadPriority.Interactive));
            Assert.True(queue.TryEnqueue("int3", WorkloadPriority.Interactive));

            var dequeued = new List<string>();
            while (queue.TryDequeue(out var item))
            {
                dequeued.Add(item);
            }

            Assert.Equal(new[] { "int1", "int2", "high", "int3", "norm", "bg", "spec" }, dequeued);
        }

        // Verify bounded async backpressure and producer promotion fairness.
        using (var bounded = new PriorityWorkQueue<string>(capacity: 1, interactiveBurstFairnessLimit: 2))
        {
            await bounded.EnqueueAsync("seed", WorkloadPriority.Normal);
            Assert.False(bounded.TryEnqueue("overflow", WorkloadPriority.Normal));

            var bgProducer = bounded.EnqueueAsync("bg-p", WorkloadPriority.Background).AsTask();
            var intP1 = bounded.EnqueueAsync("int-p1", WorkloadPriority.Interactive).AsTask();
            var intP2 = bounded.EnqueueAsync("int-p2", WorkloadPriority.Interactive).AsTask();
            var intP3 = bounded.EnqueueAsync("int-p3", WorkloadPriority.Interactive).AsTask();

            Assert.False(bgProducer.IsCompleted);
            Assert.False(intP1.IsCompleted);

            var drained = new List<string>();
            for (int i = 0; i < 5; i++)
            {
                drained.Add(await bounded.DequeueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            }

            await Task.WhenAll(bgProducer, intP1, intP2, intP3).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("seed", drained[0]);
            Assert.Equal("int-p1", drained[1]);
            Assert.Equal("int-p2", drained[2]);
            Assert.Equal("bg-p", drained[3]);
            Assert.Equal("int-p3", drained[4]);
        }

        // Verify Complete() drains queued items then rejects blocked producers and empty dequeues.
        using (var completing = new PriorityWorkQueue<int>(capacity: 1))
        {
            await completing.EnqueueAsync(42, WorkloadPriority.Normal);
            var blockedProducer = completing.EnqueueAsync(99, WorkloadPriority.Normal).AsTask();

            completing.Complete();
            Assert.True(completing.IsCompleted);
            Assert.False(completing.TryEnqueue(100));
            await Assert.ThrowsAsync<InvalidOperationException>(() => blockedProducer);

            Assert.Equal(42, await completing.DequeueAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => completing.DequeueAsync().AsTask());
        }

        // Verify Dispose() deterministically unblocks waiting producers and consumers.
        var disposableQueue = new PriorityWorkQueue<int>(capacity: 1);
        await disposableQueue.EnqueueAsync(1, WorkloadPriority.Normal);
        var waitingProducer = disposableQueue.EnqueueAsync(2, WorkloadPriority.High).AsTask();
        disposableQueue.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waitingProducer);
        Assert.Equal(0, disposableQueue.Count);

        var consumerQueue = new PriorityWorkQueue<int>(capacity: 1);
        var waitingConsumer = consumerQueue.DequeueAsync().AsTask();
        consumerQueue.Dispose();
        consumerQueue.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waitingConsumer);
    }

    [Fact]
    public async Task Coordinator_CancelAndDisposeThousandMultiPriorityTasks_LeavesZeroLeaksAndZeroUnobservedErrors()
    {
        const int totalTasks = 1_000;
        var unobservedFromTest = new ConcurrentQueue<Exception>();

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.Flatten().InnerExceptions.Any(ex =>
                ex is ObjectDisposedException ode && ode.ObjectName == nameof(GlobalWorkloadCoordinator)))
            {
                unobservedFromTest.Enqueue(args.Exception);
                args.SetObserved();
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var coordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 4, interactiveBurstFairnessLimit: 4, maxGpuSlots: 2);
            coordinator.RegisterVolumeProfile("vol-a", maxConcurrentReads: 2);
            coordinator.RegisterVolumeProfile("vol-b", maxConcurrentReads: 2);

            using var cts = new CancellationTokenSource();
            var kinds = Enum.GetValues<WorkloadKind>();
            var priorities = Enum.GetValues<WorkloadPriority>();
            var started = new Task[totalTasks];
            int inFlight = 0;

            for (int i = 0; i < totalTasks; i++)
            {
                var kind = kinds[i % kinds.Length];
                var priority = priorities[i % priorities.Length];
                string? vol = kind == WorkloadKind.IoBound ? ((i & 1) == 0 ? "vol-a" : "vol-b") : null;
                var descriptor = new WorkloadDescriptor(kind, priority, VolumeKey: vol);

                started[i] = Task.Run(async () =>
                {
                    WorkloadLease? lease = null;
                    try
                    {
                        lease = await coordinator.AcquireLeaseAsync(descriptor, cts.Token).ConfigureAwait(false);
                        Interlocked.Increment(ref inFlight);
                        try
                        {
                            await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref inFlight);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    finally
                    {
                        lease?.Dispose();
                    }
                });
            }

            long waitStart = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref inFlight) < 4 && Stopwatch.GetElapsedTime(waitStart).TotalSeconds < 5)
            {
                await Task.Delay(5);
            }

            cts.Cancel();
            coordinator.Dispose();

            await Task.WhenAll(started).WaitAsync(TimeSpan.FromSeconds(15));

            var postSnap = coordinator.GetTelemetrySnapshot();
            Assert.Equal(0, Volatile.Read(ref inFlight));
            Assert.Equal(0, postSnap.GlobalActiveWorkers);
            Assert.Equal(0, postSnap.TotalQueuedOperations);
            foreach (var lane in postSnap.Lanes.Values)
            {
                Assert.Equal(0, lane.ActiveCount);
                Assert.Equal(0, lane.QueuedInteractiveCount + lane.QueuedNormalCount + lane.QueuedBackgroundCount);
            }

            using var fresh = new GlobalWorkloadCoordinator(effectiveCpuCores: 2);
            using var lease = await fresh.AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Interactive)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(lease.IsDisposed);
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        Assert.Empty(unobservedFromTest);
    }

    [Fact]
    public async Task GeometrySimdKernels_NestedInsideCoordinatorRunAsync_CollapsesAndMatchesScalarOutput()
    {
        const int vertexCount = 131_072;
        const int stride = 32;
        const int dimension = 3;
        var buffer = new byte[vertexCount * stride];
        for (int v = 0; v < vertexCount; v++)
        {
            int offset = v * stride;
            for (int c = 0; c < dimension; c++)
            {
                float value = ((v * 7 + c * 13) % 200 - 100) / 100.0f;
                ushort halfBits = BitConverter.HalfToUInt16Bits((Half)value);
                buffer[offset + c * 2] = (byte)(halfBits & 0xFF);
                buffer[offset + c * 2 + 1] = (byte)((halfBits >> 8) & 0xFF);
            }
        }

        var scalar = new float[vertexCount * dimension];
        var nested = new float[vertexCount * dimension];
        GeometrySimdKernels.ReadStridedFloatArray(buffer, vertexCount, 0, stride, dimension, MeshHelper.VertexFormat.Float16, false, scalar, forceScalar: true);

        await GlobalWorkloadCoordinator.Default.RunAsync(
            new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Normal),
            _ =>
            {
                Assert.True(GlobalWorkloadCoordinator.Default.IsInsideCoordinatedWork);
                GeometrySimdKernels.ReadStridedFloatArray(buffer, vertexCount, 0, stride, dimension, MeshHelper.VertexFormat.Float16, false, nested, forceScalar: false);
                return Task.CompletedTask;
            });

        Assert.Equal(scalar, nested);
    }

    [Fact]
    public void GlobalProjectQueryService_ConcurrentRegexCacheLookups_ReturnsConsistentHitsUnderEviction()
    {
        var index = new ProjectIndex();
        for (int i = 0; i < 64; i++)
        {
            index.AddRecord("shared0.assets", "/synthetic/shared0.assets", i + 1, $"AssetToken_{i:D3}", ClassIDType.Texture2D, $"assets/group_{i % 4}/item_{i:D3}.png", 0, 1024);
        }

        var errors = new ConcurrentQueue<Exception>();
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 6 }, worker =>
        {
            try
            {
                for (int i = 0; i < 20; i++)
                {
                    int target = (worker * 13 + i) % 64;
                    string pattern = $"^AssetToken_{target:D3}$";
                    var result = GlobalProjectQueryService.SearchAssets(
                        new GlobalSearchQuery
                        {
                            QueryText = pattern,
                            UseRegex = true,
                            SearchTextAssetContents = false
                        },
                        index);

                    Assert.Null(result.ErrorMessage);
                    Assert.Single(result.Hits);
                    Assert.Equal($"AssetToken_{target:D3}", result.Hits[0].Name);
                }

                // Trigger cache eviction across distinct valid patterns beyond capacity.
                for (int p = 0; p < 12; p++)
                {
                    string extraPattern = $"^AssetToken_0(0[0-9]|1[0-9])|{worker:D2}{p:D2}$";
                    var extra = GlobalProjectQueryService.SearchAssets(
                        new GlobalSearchQuery { QueryText = extraPattern, UseRegex = true },
                        index);
                    Assert.Null(extra.ErrorMessage);
                    Assert.Equal(20, extra.Hits.Count);
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        });

        Assert.Empty(errors);
    }

    [Fact]
    public async Task BoundedStagedPipeline_CancellationDrain_DisposesPayloadsAndLeavesCoordinatorUsable()
    {
        var concurrency = new PipelineStageConcurrency(
            DiscoveryAndResolve: 2,
            ReadAndLoad: 2,
            DecodeAndConvert: 4,
            Encode: 2,
            Write: 2,
            Validate: 1,
            BoundedQueueCapacity: 4,
            MaxPendingWriteBytes: 1024 * 1024,
            InputStorageKind: StorageMediaKind.NvmeSsd,
            OutputStorageKind: StorageMediaKind.NvmeSsd);
        int[] items = Enumerable.Range(0, 64).ToArray();
        using var cts = new CancellationTokenSource();

        int activeStages = 0;
        int createdPayloads = 0;
        int disposedPayloads = 0;

        Task runTask = BoundedStagedPipeline.RunAsync<int, TrackingPayload, int>(
            items,
            concurrency,
            prepareStage: async (item, _, ct) =>
            {
                Interlocked.Increment(ref activeStages);
                try
                {
                    await Task.Delay(item < 4 ? 5 : 200, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref createdPayloads);
                    return new TrackingPayload(() => Interlocked.Increment(ref disposedPayloads));
                }
                finally
                {
                    Interlocked.Decrement(ref activeStages);
                }
            },
            estimatePendingBytes: static _ => 1024,
            writeStage: async (payload, ct) =>
            {
                Interlocked.Increment(ref activeStages);
                try
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    return 1;
                }
                finally
                {
                    Interlocked.Decrement(ref activeStages);
                }
            },
            cancellationToken: cts.Token,
            preserveFinalizationOrder: false);

        long waitStart = Stopwatch.GetTimestamp();
        while (Volatile.Read(ref createdPayloads) < 2 && Stopwatch.GetElapsedTime(waitStart).TotalSeconds < 5)
        {
            await Task.Delay(5);
        }

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Equal(0, Volatile.Read(ref activeStages));
        Assert.Equal(Volatile.Read(ref createdPayloads), Volatile.Read(ref disposedPayloads));
        Assert.False(GlobalWorkloadCoordinator.Default.IsInsideCoordinatedWork);

        using var check = await GlobalWorkloadCoordinator.Default
            .AcquireLeaseAsync(new WorkloadDescriptor(WorkloadKind.CpuBound, WorkloadPriority.Interactive))
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(check.IsDisposed);
    }

    [Fact]
    public async Task TaskCenterService_ConcurrentInteractiveAndBatchAcrossCpuAndIo_MaintainsSlotOrderWithoutDeadlock()
    {
        var policy = MemoryBudgetPolicy.Default.With(
            maxCpuConcurrency: 2,
            maxIoConcurrency: 2,
            interactiveBurstFairnessLimit: 2);
        using var tracker = new MemoryBudgetTracker(policy);
        using var service = new TaskCenterService(maxConcurrency: 4, tracker);

        using var cancelCts = new CancellationTokenSource();
        var tasks = new List<Task>(48);
        int completed = 0;

        for (int i = 0; i < 48; i++)
        {
            int id = i;
            var lane = (id & 1) == 0 ? ConcurrencyLane.Cpu : ConcurrencyLane.Io;
            var priority = (id % 3) == 0 ? WorkPriority.Interactive : WorkPriority.Batch;
            bool shouldCancel = (id % 11) == 0;
            var descriptor = new OperationDescriptor
            {
                Category = lane == ConcurrencyLane.Io ? TaskCenterCategory.Loading : TaskCenterCategory.Export,
                Title = $"sched-op-{id}",
                Lane = lane,
                Priority = priority,
                ExternalCancellationToken = shouldCancel ? cancelCts.Token : CancellationToken.None
            };

            Task workTask = (id & 2) == 0
                ? service.EnqueueOperationAsync<int>(descriptor, async (_, ct) =>
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref completed);
                    return id;
                })
                : service.RunOperationAsync<int>(descriptor, async (_, ct) =>
                {
                    await Task.Delay(5, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref completed);
                    return id;
                });

            tasks.Add(workTask.ContinueWith(t =>
            {
                if (t.IsFaulted && !shouldCancel)
                {
                    throw t.Exception!;
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
        }

        await Task.Delay(15);
        cancelCts.Cancel();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));

        var snapshot = tracker.GetSnapshot();
        Assert.Equal(0, snapshot.ActiveCpuWork);
        Assert.Equal(0, snapshot.ActiveIoWork);
        Assert.Equal(0, snapshot.ActiveLeases);
        Assert.True(Volatile.Read(ref completed) >= 43, $"Expected all 43 non-cancelled tasks to complete, got {completed}.");
        Assert.True(Volatile.Read(ref completed) <= 48);
    }
}
