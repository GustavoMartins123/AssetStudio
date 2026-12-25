#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace AssetStudio.Tests.Endurance;

public enum EnduranceGrowthClassification
{
    Stable,
    LegitimateCacheGrowth,
    RuntimeRetainedMemory,
    EffectiveLeak
}

public sealed record EnduranceMetricTrend(
    string MetricName,
    double SlopePerStep,
    double BaselineValue,
    double PeakValue,
    double PostCleanupValue,
    EnduranceGrowthClassification Classification,
    string Detail);

public sealed record EnduranceStabilityVerdict(
    bool Passed,
    EnduranceGrowthClassification OverallClassification,
    IReadOnlyList<EnduranceMetricTrend> Trends,
    IReadOnlyList<string> SurvivingWeakReferences,
    IReadOnlyList<string> FailureReasons);

public sealed record EnduranceStabilityThresholds(
    long ManagedHeapAbsoluteToleranceBytes = 4L * 1024 * 1024,
    double ManagedHeapGrowthToleranceRatio = 0.25,
    long NativeMemoryAbsoluteToleranceBytes = 16L * 1024 * 1024,
    double NativeMemoryGrowthToleranceRatio = 0.30,
    long VramAbsoluteToleranceBytes = 4L * 1024 * 1024,
    double VramGrowthToleranceRatio = 0.20,
    int PooledFileHandleTolerance = 4,
    int OsFileHandleTolerance = 8,
    int ThreadCountTolerance = 8,
    long ActiveTimerTolerance = 2,
    long PendingWorkItemTolerance = 4,
    int CoordinatorQueuedTaskTolerance = 0,
    int EventSubscriptionTolerance = 0,
    int ShaderTextureCountTolerance = 0,
    long ShaderTextureBytesTolerance = 0,
    long BufferBytesAbsoluteTolerance = 1L * 1024 * 1024,
    double BufferBytesGrowthToleranceRatio = 0.15,
    int SqlitePendingWritesTolerance = 0,
    long TrackedCacheAbsoluteToleranceBytes = 1L * 1024 * 1024,
    double TrackedCacheGrowthToleranceRatio = 0.15,
    double CacheCorrelationMinRatio = 0.50,
    double PlateauLateSlopeRatioThreshold = 0.15,
    double MonotonicRSquaredThreshold = 0.65);

public sealed class EnduranceOwnershipTracker
{
    private readonly object _gate = new();
    private readonly List<(string Label, WeakReference<object> Reference)> _entries = new();

    public int TrackedCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public void Track(string label, object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        string resolvedLabel = string.IsNullOrWhiteSpace(label) ? target.GetType().FullName ?? target.GetType().Name : label;
        var reference = new WeakReference<object>(target);
        lock (_gate)
        {
            _entries.Add((resolvedLabel, reference));
        }
    }

    public IReadOnlyList<string> VerifyAllCollectedAfterGc(int maxGcPasses = 4)
    {
        int passes = Math.Max(1, maxGcPasses);
        (string Label, WeakReference<object> Reference)[] snapshot;
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return Array.Empty<string>();
            }

            snapshot = _entries.ToArray();
        }

        List<string> surviving = new();
        for (int pass = 0; pass < passes; pass++)
        {
            EnduranceResourceMonitor.ForceCompactingGc();
            surviving.Clear();
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (IsTargetAlive(snapshot[i].Reference))
                {
                    surviving.Add(snapshot[i].Label);
                }
            }

            if (surviving.Count == 0)
            {
                return Array.Empty<string>();
            }
        }

        return surviving.ToArray();
    }

    public IReadOnlyList<string> VerifyAndPruneCollectedAfterGc(int maxGcPasses = 4)
    {
        int passes = Math.Max(1, maxGcPasses);
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return Array.Empty<string>();
            }
        }

        List<string> surviving = new();
        for (int pass = 0; pass < passes; pass++)
        {
            EnduranceResourceMonitor.ForceCompactingGc();
            surviving.Clear();
            lock (_gate)
            {
                int writeIndex = 0;
                for (int i = 0; i < _entries.Count; i++)
                {
                    (string label, WeakReference<object> reference) = _entries[i];
                    if (IsTargetAlive(reference))
                    {
                        _entries[writeIndex++] = (label, reference);
                        surviving.Add(label);
                    }
                }

                if (writeIndex < _entries.Count)
                {
                    _entries.RemoveRange(writeIndex, _entries.Count - writeIndex);
                }
            }

            if (surviving.Count == 0)
            {
                return Array.Empty<string>();
            }
        }

        return surviving.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsTargetAlive(WeakReference<object> reference)
        => reference.TryGetTarget(out _);
}

public sealed class EnduranceLeakClassifier
{
    private readonly record struct RegressionStats(double SlopePerStep, double RSquared, double TotalDelta);

    public static EnduranceStabilityVerdict Analyze(
        IReadOnlyList<EnduranceResourceSample> samples,
        EnduranceResourceSample? postCleanupSample = null,
        IReadOnlyList<string>? survivingWeakRefs = null,
        EnduranceStabilityThresholds? thresholds = null)
    {
        EnduranceStabilityThresholds tol = thresholds ?? new EnduranceStabilityThresholds();
        IReadOnlyList<string> survivors = survivingWeakRefs == null
            ? Array.Empty<string>()
            : survivingWeakRefs.Where(static s => !string.IsNullOrWhiteSpace(s)).ToArray();

        if ((samples == null || samples.Count == 0) && postCleanupSample == null)
        {
            return new EnduranceStabilityVerdict(
                Passed: false,
                OverallClassification: EnduranceGrowthClassification.EffectiveLeak,
                Trends: Array.Empty<EnduranceMetricTrend>(),
                SurvivingWeakReferences: survivors,
                FailureReasons: new[] { "No resource samples were recorded." });
        }

        IReadOnlyList<EnduranceResourceSample> activeSamples = samples != null && samples.Count > 0
            ? samples
            : new[] { postCleanupSample! };
        EnduranceResourceSample baseline = activeSamples[0];
        EnduranceResourceSample post = postCleanupSample ?? activeSamples[^1];
        bool hasExplicitPostCleanup = postCleanupSample != null;

        var trends = new List<EnduranceMetricTrend>();
        var failureReasons = new List<string>();

        if (survivors.Count > 0)
        {
            failureReasons.Add($"Surviving weak references after GC ({survivors.Count}): {string.Join(", ", survivors)}");
        }

        double managedTol = ComputeTolerance(baseline.ManagedHeapBytes, tol.ManagedHeapAbsoluteToleranceBytes, tol.ManagedHeapGrowthToleranceRatio);
        double nativeTol = ComputeTolerance(baseline.NativeHeapEstimateBytes, tol.NativeMemoryAbsoluteToleranceBytes, tol.NativeMemoryGrowthToleranceRatio);
        double committedTol = ComputeTolerance(baseline.GcCommittedBytes, tol.NativeMemoryAbsoluteToleranceBytes, tol.NativeMemoryGrowthToleranceRatio);
        double privateTol = ComputeTolerance(baseline.PrivateMemoryBytes, tol.NativeMemoryAbsoluteToleranceBytes, tol.NativeMemoryGrowthToleranceRatio);
        double workingSetTol = ComputeTolerance(baseline.WorkingSetBytes, tol.NativeMemoryAbsoluteToleranceBytes, tol.NativeMemoryGrowthToleranceRatio);
        double vramTol = ComputeTolerance(baseline.VramUsedBytes, tol.VramAbsoluteToleranceBytes, tol.VramGrowthToleranceRatio);
        double bufferTol = ComputeTolerance(baseline.BufferRetainedBytes, tol.BufferBytesAbsoluteTolerance, tol.BufferBytesGrowthToleranceRatio);
        double cacheTol = ComputeTolerance(baseline.TrackedCacheBytes, tol.TrackedCacheAbsoluteToleranceBytes, tol.TrackedCacheGrowthToleranceRatio);

        double peakCacheDelta = ComputePeak(activeSamples, static s => s.TrackedCacheBytes) - baseline.TrackedCacheBytes;
        double postCacheDelta = post.TrackedCacheBytes - baseline.TrackedCacheBytes;
        bool cacheClearedAfterCleanup = postCacheDelta <= cacheTol;
        bool noSurvivingWeakRefs = survivors.Count == 0;

        EnduranceMetricTrend managedTrend = ClassifyMemoryMetric(
            "ManagedHeapBytes",
            activeSamples,
            post,
            static s => s.ManagedHeapBytes,
            managedTol,
            peakCacheDelta,
            cacheClearedAfterCleanup,
            hasExplicitPostCleanup,
            allowRuntimeRetainedPlateau: false,
            managedHeapRecovered: false,
            nativeHeapRecovered: false,
            noSurvivingWeakRefs: noSurvivingWeakRefs,
            tol);
        trends.Add(managedTrend);

        bool managedHeapRecovered = (post.ManagedHeapBytes - baseline.ManagedHeapBytes) <= managedTol
            && managedTrend.Classification != EnduranceGrowthClassification.EffectiveLeak;

        EnduranceMetricTrend nativeHeapTrend = ClassifyMemoryMetric(
            "NativeHeapEstimateBytes",
            activeSamples,
            post,
            static s => s.NativeHeapEstimateBytes,
            nativeTol,
            peakCacheDelta,
            cacheClearedAfterCleanup,
            hasExplicitPostCleanup,
            allowRuntimeRetainedPlateau: false,
            managedHeapRecovered: managedHeapRecovered,
            nativeHeapRecovered: false,
            noSurvivingWeakRefs: noSurvivingWeakRefs,
            tol);
        trends.Add(nativeHeapTrend);

        bool nativeHeapRecovered = (post.NativeHeapEstimateBytes - baseline.NativeHeapEstimateBytes) <= nativeTol
            && nativeHeapTrend.Classification != EnduranceGrowthClassification.EffectiveLeak;

        trends.Add(ClassifyMemoryMetric(
            "GcCommittedBytes",
            activeSamples,
            post,
            static s => s.GcCommittedBytes,
            committedTol,
            peakCacheDelta,
            cacheClearedAfterCleanup,
            hasExplicitPostCleanup,
            allowRuntimeRetainedPlateau: true,
            managedHeapRecovered: managedHeapRecovered,
            nativeHeapRecovered: nativeHeapRecovered,
            noSurvivingWeakRefs: noSurvivingWeakRefs,
            tol));

        trends.Add(ClassifyMemoryMetric(
            "GcFragmentedBytes",
            activeSamples,
            post,
            static s => s.GcFragmentedBytes,
            committedTol,
            peakCacheDelta,
            cacheClearedAfterCleanup,
            hasExplicitPostCleanup,
            allowRuntimeRetainedPlateau: true,
            managedHeapRecovered: managedHeapRecovered,
            nativeHeapRecovered: nativeHeapRecovered,
            noSurvivingWeakRefs: noSurvivingWeakRefs,
            tol));

        trends.Add(ClassifyMemoryMetric(
            "PrivateMemoryBytes",
            activeSamples,
            post,
            static s => s.PrivateMemoryBytes,
            privateTol,
            peakCacheDelta,
            cacheClearedAfterCleanup,
            hasExplicitPostCleanup,
            allowRuntimeRetainedPlateau: true,
            managedHeapRecovered: managedHeapRecovered,
            nativeHeapRecovered: nativeHeapRecovered,
            noSurvivingWeakRefs: noSurvivingWeakRefs,
            tol));

        trends.Add(ClassifyMemoryMetric(
            "WorkingSetBytes",
            activeSamples,
            post,
            static s => s.WorkingSetBytes,
            workingSetTol,
            peakCacheDelta,
            cacheClearedAfterCleanup,
            hasExplicitPostCleanup,
            allowRuntimeRetainedPlateau: true,
            managedHeapRecovered: managedHeapRecovered,
            nativeHeapRecovered: nativeHeapRecovered,
            noSurvivingWeakRefs: noSurvivingWeakRefs,
            tol));

        trends.Add(ClassifyMemoryMetric(
            "VramUsedBytes",
            activeSamples,
            post,
            static s => s.VramUsedBytes,
            vramTol,
            peakCacheDelta,
            cacheClearedAfterCleanup,
            hasExplicitPostCleanup,
            allowRuntimeRetainedPlateau: false,
            managedHeapRecovered: managedHeapRecovered,
            nativeHeapRecovered: nativeHeapRecovered,
            noSurvivingWeakRefs: noSurvivingWeakRefs,
            tol));

        trends.Add(ClassifyDeltaBoundedMetric("VramResidentCount", activeSamples, post, static s => s.VramResidentCount, 0.0, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyDeltaBoundedMetric("PooledFileHandles", activeSamples, post, static s => s.PooledFileHandles, tol.PooledFileHandleTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyOsHandleMetric(activeSamples, post, tol, noSurvivingWeakRefs));
        trends.Add(ClassifyDeltaBoundedMetric("ProcessThreadCount", activeSamples, post, static s => s.ProcessThreadCount, tol.ThreadCountTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyDeltaBoundedMetric("ThreadPoolThreadCount", activeSamples, post, static s => s.ThreadPoolThreadCount, tol.ThreadCountTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyDeltaBoundedMetric("ActiveTimerCount", activeSamples, post, static s => s.ActiveTimerCount, tol.ActiveTimerTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyDeltaBoundedMetric("PendingWorkItemCount", activeSamples, post, static s => s.PendingWorkItemCount, tol.PendingWorkItemTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyAbsoluteZeroResidualMetric("CoordinatorQueuedTasks", activeSamples, post, static s => s.CoordinatorQueuedTasks, tol.CoordinatorQueuedTaskTolerance));
        trends.Add(ClassifyInformationalMetric("ActiveOperationCount", activeSamples, post, static s => s.ActiveOperationCount, "In-flight coordinator worker count."));
        trends.Add(ClassifyAbsoluteZeroResidualMetric("TrackedChildProcessCount", activeSamples, post, static s => s.TrackedChildProcessCount, 0.0));
        trends.Add(ClassifyDeltaBoundedMetric("EventSubscriptionCount", activeSamples, post, static s => s.EventSubscriptionCount, tol.EventSubscriptionTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyAbsoluteZeroResidualMetric("GraphicsActiveLeases", activeSamples, post, static s => s.GraphicsActiveLeases, 0.0));
        trends.Add(ClassifyInformationalMetric("GraphicsPooledDevices", activeSamples, post, static s => s.GraphicsPooledDevices, "Reusable graphics device pool entries."));
        trends.Add(ClassifyInformationalMetric("GraphicsDeviceDiscards", activeSamples, post, static s => s.GraphicsDeviceDiscards, "Cumulative discarded graphics devices."));
        trends.Add(ClassifyDeltaBoundedMetric("ShaderCacheTextureCount", activeSamples, post, static s => s.ShaderCacheTextureCount, tol.ShaderTextureCountTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyDeltaBoundedMetric("ShaderCacheTextureBytes", activeSamples, post, static s => s.ShaderCacheTextureBytes, tol.ShaderTextureBytesTolerance, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyDeltaBoundedMetric("BufferRetainedBytes", activeSamples, post, static s => s.BufferRetainedBytes, bufferTol, hasExplicitPostCleanup, tol));
        trends.Add(ClassifyAbsoluteZeroResidualMetric("TempFileCount", activeSamples, post, static s => s.TempFileCount, 0.0));
        trends.Add(ClassifyAbsoluteZeroResidualMetric("TempFileBytes", activeSamples, post, static s => s.TempFileBytes, 0.0));
        trends.Add(ClassifyInformationalMetric("SqliteReadConnectionsOpened", activeSamples, post, static s => s.SqliteReadConnectionsOpened, "Cumulative SQLite read connections opened."));
        trends.Add(ClassifyAbsoluteZeroResidualMetric("SqliteResidualWalShmFiles", activeSamples, post, static s => s.SqliteResidualWalShmFiles, 0.0));
        trends.Add(ClassifyAbsoluteZeroResidualMetric("SqlitePendingWrites", activeSamples, post, static s => s.SqlitePendingWrites, tol.SqlitePendingWritesTolerance));
        trends.Add(ClassifyTrackedCacheMetric(activeSamples, post, cacheTol, hasExplicitPostCleanup, tol));

        EnduranceGrowthClassification overall = EnduranceGrowthClassification.Stable;
        for (int i = 0; i < trends.Count; i++)
        {
            EnduranceMetricTrend trend = trends[i];
            if (trend.Classification == EnduranceGrowthClassification.EffectiveLeak)
            {
                failureReasons.Add($"{trend.MetricName}: {trend.Detail}");
                overall = EnduranceGrowthClassification.EffectiveLeak;
            }
            else if (trend.Classification == EnduranceGrowthClassification.RuntimeRetainedMemory
                     && overall != EnduranceGrowthClassification.EffectiveLeak)
            {
                overall = EnduranceGrowthClassification.RuntimeRetainedMemory;
            }
            else if (trend.Classification == EnduranceGrowthClassification.LegitimateCacheGrowth
                     && overall == EnduranceGrowthClassification.Stable)
            {
                overall = EnduranceGrowthClassification.LegitimateCacheGrowth;
            }
        }

        if (survivors.Count > 0)
        {
            overall = EnduranceGrowthClassification.EffectiveLeak;
        }

        bool passed = overall != EnduranceGrowthClassification.EffectiveLeak && failureReasons.Count == 0;
        return new EnduranceStabilityVerdict(
            Passed: passed,
            OverallClassification: overall,
            Trends: trends,
            SurvivingWeakReferences: survivors,
            FailureReasons: failureReasons);
    }

    private static EnduranceMetricTrend ClassifyMemoryMetric(
        string metricName,
        IReadOnlyList<EnduranceResourceSample> activeSamples,
        EnduranceResourceSample postSample,
        Func<EnduranceResourceSample, double> selector,
        double tolerance,
        double peakCacheDelta,
        bool cacheClearedAfterCleanup,
        bool hasExplicitPostCleanup,
        bool allowRuntimeRetainedPlateau,
        bool managedHeapRecovered,
        bool nativeHeapRecovered,
        bool noSurvivingWeakRefs,
        EnduranceStabilityThresholds thresholds)
    {
        double baseline = selector(activeSamples[0]);
        double peak = ComputePeak(activeSamples, selector);
        double postValue = selector(postSample);
        double peakDelta = peak - baseline;
        double postDelta = postValue - baseline;
        RegressionStats fullReg = ComputeRegression(activeSamples, 0, activeSamples.Count, selector);

        bool activeCacheExplained = peakDelta > tolerance
            && peakCacheDelta > 0.0
            && peakCacheDelta >= peakDelta * thresholds.CacheCorrelationMinRatio;

        if (postDelta <= tolerance)
        {
            if (activeCacheExplained && cacheClearedAfterCleanup)
            {
                return new EnduranceMetricTrend(
                    metricName,
                    fullReg.SlopePerStep,
                    baseline,
                    peak,
                    postValue,
                    EnduranceGrowthClassification.LegitimateCacheGrowth,
                    $"Peak rose +{peakDelta:N0} tracked by cache growth (+{peakCacheDelta:N0}) and returned to baseline (delta {postDelta:+0;-0;0} <= tol {tolerance:N0}).");
            }

            if (!hasExplicitPostCleanup && IsMonotonicUnboundedClimb(activeSamples, selector, tolerance, thresholds))
            {
                return new EnduranceMetricTrend(
                    metricName,
                    fullReg.SlopePerStep,
                    baseline,
                    peak,
                    postValue,
                    EnduranceGrowthClassification.EffectiveLeak,
                    $"Sustained monotonic climb without post-cleanup recovery (slope {fullReg.SlopePerStep:N2}/step, R2 {fullReg.RSquared:F2}).");
            }

            return new EnduranceMetricTrend(
                metricName,
                fullReg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.Stable,
                $"Returned within baseline tolerance (delta {postDelta:+0;-0;0} <= tol {tolerance:N0}).");
        }

        if (allowRuntimeRetainedPlateau
            && managedHeapRecovered
            && nativeHeapRecovered
            && noSurvivingWeakRefs
            && IsPlateau(activeSamples, selector, tolerance, thresholds))
        {
            return new EnduranceMetricTrend(
                metricName,
                fullReg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.RuntimeRetainedMemory,
                $"Elevated warmup plateau (delta +{postDelta:N0}) with flat late window while managed heap, native heap, and weak references recovered cleanly.");
        }

        if (activeCacheExplained && !cacheClearedAfterCleanup)
        {
            return new EnduranceMetricTrend(
                metricName,
                fullReg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.EffectiveLeak,
                $"Elevated after cleanup (delta +{postDelta:N0} > tol {tolerance:N0}) and tracked cache was not released.");
        }

        return new EnduranceMetricTrend(
            metricName,
            fullReg.SlopePerStep,
            baseline,
            peak,
            postValue,
            EnduranceGrowthClassification.EffectiveLeak,
            $"Did not return to baseline after cleanup (baseline {baseline:N0}, post {postValue:N0}, delta +{postDelta:N0} > tol {tolerance:N0}, slope {fullReg.SlopePerStep:N2}/step).");
    }

    private static EnduranceMetricTrend ClassifyTrackedCacheMetric(
        IReadOnlyList<EnduranceResourceSample> activeSamples,
        EnduranceResourceSample postSample,
        double tolerance,
        bool hasExplicitPostCleanup,
        EnduranceStabilityThresholds thresholds)
    {
        double baseline = activeSamples[0].TrackedCacheBytes;
        double peak = ComputePeak(activeSamples, static s => s.TrackedCacheBytes);
        double postValue = postSample.TrackedCacheBytes;
        double peakDelta = peak - baseline;
        double postDelta = postValue - baseline;
        RegressionStats reg = ComputeRegression(activeSamples, 0, activeSamples.Count, static s => s.TrackedCacheBytes);

        if (postDelta <= tolerance)
        {
            if (peakDelta > tolerance)
            {
                return new EnduranceMetricTrend(
                    "TrackedCacheBytes",
                    reg.SlopePerStep,
                    baseline,
                    peak,
                    postValue,
                    EnduranceGrowthClassification.LegitimateCacheGrowth,
                    $"Cache expanded during active run (+{peakDelta:N0}) and cleared cleanly (delta {postDelta:+0;-0;0} <= tol {tolerance:N0}).");
            }

            return new EnduranceMetricTrend(
                "TrackedCacheBytes",
                reg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.Stable,
                $"Cache remained bounded (delta {postDelta:+0;-0;0} <= tol {tolerance:N0}).");
        }

        if (!hasExplicitPostCleanup && !IsMonotonicUnboundedClimb(activeSamples, static s => s.TrackedCacheBytes, tolerance, thresholds))
        {
            return new EnduranceMetricTrend(
                "TrackedCacheBytes",
                reg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.LegitimateCacheGrowth,
                $"Cache plateaued without unbounded growth (delta +{postDelta:N0}, slope {reg.SlopePerStep:N2}/step).");
        }

        return new EnduranceMetricTrend(
            "TrackedCacheBytes",
            reg.SlopePerStep,
            baseline,
            peak,
            postValue,
            EnduranceGrowthClassification.EffectiveLeak,
            $"Cache remained above baseline after cleanup (baseline {baseline:N0}, post {postValue:N0}, delta +{postDelta:N0} > tol {tolerance:N0}).");
    }

    private static EnduranceMetricTrend ClassifyOsHandleMetric(
        IReadOnlyList<EnduranceResourceSample> activeSamples,
        EnduranceResourceSample postSample,
        EnduranceStabilityThresholds thresholds,
        bool noSurvivingWeakRefs)
    {
        EnduranceResourceSample first = activeSamples[0];
        double baseline = first.OsFileHandles;
        double peak = ComputePeak(activeSamples, static s => s.OsFileHandles);
        double postValue = postSample.OsFileHandles;
        double postDelta = postValue - baseline;
        RegressionStats reg = ComputeRegression(activeSamples, 0, activeSamples.Count, static s => s.OsFileHandles);

        if (postDelta <= thresholds.OsFileHandleTolerance)
        {
            return new EnduranceMetricTrend(
                "OsFileHandles",
                reg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.Stable,
                $"Within baseline tolerance (delta {postDelta:+0;-0;0} <= tol {thresholds.OsFileHandleTolerance:N0}).");
        }

        int processThreadDelta = Math.Max(0, postSample.ProcessThreadCount - first.ProcessThreadCount);
        int poolThreadDelta = Math.Max(0, postSample.ThreadPoolThreadCount - first.ThreadPoolThreadCount);
        int retainedThreadDelta = Math.Max(processThreadDelta, poolThreadDelta);
        bool threadsWithinTolerance = processThreadDelta <= thresholds.ThreadCountTolerance
            && poolThreadDelta <= thresholds.ThreadCountTolerance;
        bool noFileOrDbResiduals = postSample.PooledFileHandles <= first.PooledFileHandles + thresholds.PooledFileHandleTolerance
            && postSample.SqliteResidualWalShmFiles == 0
            && postSample.TempFileCount == 0
            && postSample.TrackedChildProcessCount == 0
            && noSurvivingWeakRefs;

        // Each runtime-retained OS/ThreadPool thread on Windows owns ~4-5 kernel handles (thread, wait events, token).
        double runtimeThreadAdjustedTolerance = thresholds.OsFileHandleTolerance + retainedThreadDelta * 5.0;
        bool flatPostWarmup = activeSamples.Count < 4
            || IsPlateau(activeSamples, static s => s.OsFileHandles, runtimeThreadAdjustedTolerance, thresholds);

        if (retainedThreadDelta > 0
            && threadsWithinTolerance
            && noFileOrDbResiduals
            && flatPostWarmup
            && postDelta <= runtimeThreadAdjustedTolerance)
        {
            return new EnduranceMetricTrend(
                "OsFileHandles",
                reg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.RuntimeRetainedMemory,
                $"Runtime-retained kernel handles explained by +{retainedThreadDelta} retained thread(s) with flat plateau and zero file/SQLite/WeakRef leaks (delta +{postDelta:N0} <= thread-adjusted {runtimeThreadAdjustedTolerance:N0}).");
        }

        return new EnduranceMetricTrend(
            "OsFileHandles",
            reg.SlopePerStep,
            baseline,
            peak,
            postValue,
            EnduranceGrowthClassification.EffectiveLeak,
            $"Leaked above baseline (baseline {baseline:N0}, post {postValue:N0}, delta +{postDelta:N0} > tol {thresholds.OsFileHandleTolerance:N0}).");
    }

    private static EnduranceMetricTrend ClassifyDeltaBoundedMetric(
        string metricName,
        IReadOnlyList<EnduranceResourceSample> activeSamples,
        EnduranceResourceSample postSample,
        Func<EnduranceResourceSample, double> selector,
        double tolerance,
        bool hasExplicitPostCleanup,
        EnduranceStabilityThresholds thresholds)
    {
        double baseline = selector(activeSamples[0]);
        double peak = ComputePeak(activeSamples, selector);
        double postValue = selector(postSample);
        double postDelta = postValue - baseline;
        RegressionStats reg = ComputeRegression(activeSamples, 0, activeSamples.Count, selector);

        if (postDelta <= tolerance)
        {
            if (!hasExplicitPostCleanup && IsMonotonicUnboundedClimb(activeSamples, selector, tolerance, thresholds))
            {
                return new EnduranceMetricTrend(
                    metricName,
                    reg.SlopePerStep,
                    baseline,
                    peak,
                    postValue,
                    EnduranceGrowthClassification.EffectiveLeak,
                    $"Sustained monotonic climb without recovery (slope {reg.SlopePerStep:N3}/step, R2 {reg.RSquared:F2}).");
            }

            return new EnduranceMetricTrend(
                metricName,
                reg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.Stable,
                $"Within baseline tolerance (delta {postDelta:+0;-0;0} <= tol {tolerance:N0}).");
        }

        return new EnduranceMetricTrend(
            metricName,
            reg.SlopePerStep,
            baseline,
            peak,
            postValue,
            EnduranceGrowthClassification.EffectiveLeak,
            $"Leaked above baseline (baseline {baseline:N0}, post {postValue:N0}, delta +{postDelta:N0} > tol {tolerance:N0}).");
    }

    private static EnduranceMetricTrend ClassifyAbsoluteZeroResidualMetric(
        string metricName,
        IReadOnlyList<EnduranceResourceSample> activeSamples,
        EnduranceResourceSample postSample,
        Func<EnduranceResourceSample, double> selector,
        double tolerance)
    {
        double baseline = selector(activeSamples[0]);
        double peak = ComputePeak(activeSamples, selector);
        double postValue = selector(postSample);
        RegressionStats reg = ComputeRegression(activeSamples, 0, activeSamples.Count, selector);

        if (postValue <= tolerance)
        {
            return new EnduranceMetricTrend(
                metricName,
                reg.SlopePerStep,
                baseline,
                peak,
                postValue,
                EnduranceGrowthClassification.Stable,
                $"No residual items after cleanup ({postValue:N0} <= {tolerance:N0}).");
        }

        return new EnduranceMetricTrend(
            metricName,
            reg.SlopePerStep,
            baseline,
            peak,
            postValue,
            EnduranceGrowthClassification.EffectiveLeak,
            $"Residual count after cleanup: {postValue:N0} (allowed <= {tolerance:N0}).");
    }

    private static EnduranceMetricTrend ClassifyInformationalMetric(
        string metricName,
        IReadOnlyList<EnduranceResourceSample> activeSamples,
        EnduranceResourceSample postSample,
        Func<EnduranceResourceSample, double> selector,
        string detail)
    {
        double baseline = selector(activeSamples[0]);
        double peak = ComputePeak(activeSamples, selector);
        double postValue = selector(postSample);
        RegressionStats reg = ComputeRegression(activeSamples, 0, activeSamples.Count, selector);
        return new EnduranceMetricTrend(
            metricName,
            reg.SlopePerStep,
            baseline,
            peak,
            postValue,
            EnduranceGrowthClassification.Stable,
            detail);
    }

    private static bool IsPlateau(
        IReadOnlyList<EnduranceResourceSample> samples,
        Func<EnduranceResourceSample, double> selector,
        double tolerance,
        EnduranceStabilityThresholds thresholds)
    {
        if (samples.Count < 3)
        {
            return false;
        }

        int split = Math.Max(1, samples.Count / 2);
        RegressionStats early = ComputeRegression(samples, 0, split + (split < samples.Count ? 1 : 0), selector);
        RegressionStats late = ComputeRegression(samples, split, samples.Count - split, selector);

        if (late.SlopePerStep <= 0.0)
        {
            return true;
        }

        if (late.TotalDelta <= tolerance)
        {
            return true;
        }

        if (early.SlopePerStep > 0.0 && late.SlopePerStep <= early.SlopePerStep * thresholds.PlateauLateSlopeRatioThreshold)
        {
            return true;
        }

        return late.RSquared < thresholds.MonotonicRSquaredThreshold;
    }

    private static bool IsMonotonicUnboundedClimb(
        IReadOnlyList<EnduranceResourceSample> samples,
        Func<EnduranceResourceSample, double> selector,
        double tolerance,
        EnduranceStabilityThresholds thresholds)
    {
        if (samples.Count < 4)
        {
            return false;
        }

        int split = Math.Max(1, samples.Count / 2);
        RegressionStats late = ComputeRegression(samples, split, samples.Count - split, selector);
        double totalDelta = selector(samples[^1]) - selector(samples[0]);
        return totalDelta > tolerance
            && late.SlopePerStep > 0.0
            && late.TotalDelta > 0.0
            && late.RSquared >= thresholds.MonotonicRSquaredThreshold;
    }

    private static double ComputeTolerance(long baseline, long absoluteTolerance, double ratioTolerance)
    {
        double clampedBaseline = Math.Max(0L, baseline);
        return Math.Max(Math.Max(0L, absoluteTolerance), clampedBaseline * Math.Max(0.0, ratioTolerance));
    }

    private static double ComputePeak(IReadOnlyList<EnduranceResourceSample> samples, Func<EnduranceResourceSample, double> selector)
    {
        double peak = double.MinValue;
        for (int i = 0; i < samples.Count; i++)
        {
            double value = selector(samples[i]);
            if (value > peak)
            {
                peak = value;
            }
        }

        return peak == double.MinValue ? 0.0 : peak;
    }

    private static RegressionStats ComputeRegression(
        IReadOnlyList<EnduranceResourceSample> samples,
        int startIndex,
        int count,
        Func<EnduranceResourceSample, double> selector)
    {
        if (count <= 1)
        {
            return new RegressionStats(0.0, 0.0, 0.0);
        }

        bool useStepIndex = false;
        int firstStep = samples[startIndex].StepIndex;
        for (int i = 1; i < count; i++)
        {
            if (samples[startIndex + i].StepIndex != firstStep)
            {
                useStepIndex = true;
                break;
            }
        }

        double sumX = 0.0;
        double sumY = 0.0;
        for (int i = 0; i < count; i++)
        {
            EnduranceResourceSample sample = samples[startIndex + i];
            double x = useStepIndex ? sample.StepIndex : i;
            double y = selector(sample);
            sumX += x;
            sumY += y;
        }

        double meanX = sumX / count;
        double meanY = sumY / count;

        double sxx = 0.0;
        double sxy = 0.0;
        double syy = 0.0;
        for (int i = 0; i < count; i++)
        {
            EnduranceResourceSample sample = samples[startIndex + i];
            double dx = (useStepIndex ? sample.StepIndex : i) - meanX;
            double dy = selector(sample) - meanY;
            sxx += dx * dx;
            sxy += dx * dy;
            syy += dy * dy;
        }

        double slope = sxx > 0.0 ? sxy / sxx : 0.0;
        double rSquared = 0.0;
        if (sxx > 0.0 && syy > 0.0)
        {
            double correlation = sxy / Math.Sqrt(sxx * syy);
            rSquared = Math.Clamp(correlation * correlation, 0.0, 1.0);
        }

        double totalDelta = selector(samples[startIndex + count - 1]) - selector(samples[startIndex]);
        return new RegressionStats(slope, rSquared, totalDelta);
    }
}
