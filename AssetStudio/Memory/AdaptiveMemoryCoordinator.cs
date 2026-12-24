#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using AssetStudio.Scheduling;

namespace AssetStudio
{
    public sealed class AdaptiveMemoryCoordinator : IDisposable
    {
        private const MemoryRecoveryAction ModerateActions =
            MemoryRecoveryAction.DiscardExpiredEntries
            | MemoryRecoveryAction.ShrinkUnusedCaches
            | MemoryRecoveryAction.UnloadInactivePreviews
            | MemoryRecoveryAction.ReleaseOffViewportThumbnails
            | MemoryRecoveryAction.ReducePrefetch;

        private const MemoryRecoveryAction ElevatedBaseActions =
            ModerateActions
            | MemoryRecoveryAction.RemoveUnreferencedGraphicsResources
            | MemoryRecoveryAction.ReduceParallelism
            | MemoryRecoveryAction.ReduceSpeculativeOperations;

        private const MemoryRecoveryAction CriticalBaseActions =
            ElevatedBaseActions
            | MemoryRecoveryAction.SuspendSecondaryTasks
            | MemoryRecoveryAction.DeferUnnecessaryMaterializations
            | MemoryRecoveryAction.CancelIncompatibleOperations;

        private const MemoryRecoveryAction RecoveryActions =
            MemoryRecoveryAction.ShrinkUnusedCaches
            | MemoryRecoveryAction.ReducePrefetch
            | MemoryRecoveryAction.ReduceSpeculativeOperations;

        private sealed class RegistrationLease : IDisposable
        {
            private Action? _onDispose;

            public RegistrationLease(Action onDispose)
            {
                _onDispose = onDispose;
            }

            public void Dispose()
            {
                var action = Interlocked.Exchange(ref _onDispose, null);
                action?.Invoke();
            }
        }

        private sealed class CancellableOperationEntry
        {
            public readonly int Id;
            public readonly string OperationId;
            public readonly ResourcePriority Priority;
            public readonly long EstimatedBytes;
            public readonly Action CancelAction;
            public bool Cancelled;

            public CancellableOperationEntry(
                int id,
                string operationId,
                ResourcePriority priority,
                long estimatedBytes,
                Action cancelAction)
            {
                Id = id;
                OperationId = operationId;
                Priority = priority;
                EstimatedBytes = Math.Max(0L, estimatedBytes);
                CancelAction = cancelAction;
            }
        }

        private readonly MemoryBudgetTracker _tracker;
        private readonly bool _ownsTracker;
        private readonly ISystemMemorySensor _sensor;
        private readonly MemoryPressurePolicy _pressurePolicy;
        private readonly TimeProvider _timeProvider;
        private readonly string? _tempSpillDirectory;
        private readonly GlobalWorkloadCoordinator? _workloadCoordinator;
        private readonly bool _attachedCoordinatorToTracker;
        private readonly ConsolidatedMemoryLedger _ledger = new();

        private readonly object _gate = new();
        private readonly object _evaluationGate = new();
        private readonly Dictionary<int, IMemoryRecoveryParticipant> _participants = new();
        private readonly Dictionary<int, CancellableOperationEntry> _operations = new();

        private int _activeProjectCount;
        private int _nextRegistrationId;
        private MemoryPressureLevel _currentLevel = MemoryPressureLevel.Normal;
        private DateTimeOffset? _belowExitThresholdSince;
        private DateTimeOffset? _recoveryStartedUtc;
        private MemoryAdaptiveDirectives _currentDirectives;
        private SystemMemoryTelemetry _lastTelemetry;
        private MemoryRecoveryPassSummary? _lastRecoverySummary;
        private long _lastPushedPressureVersion;
        private double _lastPushedUtilization = double.NaN;
        private double _lastPushedParallelismScale = double.NaN;
        private bool _disposed;

        public event EventHandler<MemoryPressureChangedEventArgs>? PressureLevelChanged;

        public AdaptiveMemoryCoordinator(
            MemoryBudgetTracker tracker,
            ISystemMemorySensor? sensor = null,
            MemoryPressurePolicy? pressurePolicy = null,
            TimeProvider? timeProvider = null,
            string? tempSpillDirectory = null,
            bool ownsTracker = false,
            GlobalWorkloadCoordinator? workloadCoordinator = null)
        {
            _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
            _ownsTracker = ownsTracker;
            _pressurePolicy = pressurePolicy ?? MemoryPressurePolicy.Default;
            _pressurePolicy.Validate();
            _timeProvider = timeProvider ?? TimeProvider.System;
            _tempSpillDirectory = tempSpillDirectory;
            _workloadCoordinator = workloadCoordinator ?? GlobalWorkloadCoordinator.Default;
            if (_tracker.TryAttachWorkloadCoordinator(_workloadCoordinator))
            {
                _attachedCoordinatorToTracker = true;
            }
            _sensor = sensor ?? new SystemMemorySensor(defaultTempDirectory: tempSpillDirectory, timeProvider: _timeProvider);

            var now = _timeProvider.GetUtcNow();
            _lastTelemetry = new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: 0,
                AvailablePhysicalMemoryBytes: 0,
                EffectiveProcessMemoryLimitBytes: _tracker.EffectiveMaxTotalMemoryBytes,
                ContainerMemoryLimitBytes: null,
                ContainerMemoryUsageBytes: null,
                IsContainerLimitActive: false,
                SystemMemoryLoadPercent: 0.0,
                ProcessWorkingSetBytes: 0,
                OtherApplicationsMemoryBytes: 0,
                AvailableTempDiskBytes: null,
                GpuBudgetBytes: null,
                GpuUsageBytes: null,
                ActiveProjectCount: 0,
                ConcurrentOperationCount: 0,
                CapturedUtc: now);

            _currentDirectives = new MemoryAdaptiveDirectives(
                PressureLevel: MemoryPressureLevel.Normal,
                ActiveActions: MemoryRecoveryAction.None,
                ParallelismScale: 1.0,
                PrefetchScale: 1.0,
                AllowSpeculativeOperations: true,
                ShouldSpillTemporaryBuffersToDisk: false,
                SuspendSecondaryTasks: false,
                DeferUnnecessaryMaterializations: false,
                EffectiveAdaptiveBudgetBytes: _tracker.EffectiveMaxTotalMemoryBytes,
                EffectiveUtilizationRatio: 0.0,
                EvaluatedUtc: now,
                AllowAdaptivePreviewQualityReduction: _pressurePolicy.AllowAdaptivePreviewQualityReduction);
        }

        public MemoryBudgetTracker Tracker => _tracker;
        public MemoryPressurePolicy PressurePolicy => _pressurePolicy;
        public ConsolidatedMemoryLedger Ledger => _ledger;

        public MemoryAdaptiveDirectives CurrentDirectives
        {
            get
            {
                lock (_gate)
                {
                    return _currentDirectives;
                }
            }
        }

        public MemoryPressureLevel CurrentPressureLevel
        {
            get
            {
                lock (_gate)
                {
                    return _currentLevel;
                }
            }
        }

        public MemoryRecoveryPassSummary? LastRecoverySummary
        {
            get
            {
                lock (_gate)
                {
                    return _lastRecoverySummary;
                }
            }
        }

        public int ActiveProjectCount
        {
            get
            {
                lock (_gate)
                {
                    return _activeProjectCount;
                }
            }
        }

        public IDisposable RegisterActiveProject()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _activeProjectCount++;
            }

            return new RegistrationLease(() =>
            {
                lock (_gate)
                {
                    if (_activeProjectCount > 0)
                    {
                        _activeProjectCount--;
                    }
                }
            });
        }

        public IDisposable RegisterRecoveryParticipant(IMemoryRecoveryParticipant participant)
        {
            ArgumentNullException.ThrowIfNull(participant);

            int id;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                id = ++_nextRegistrationId;
                _participants[id] = participant;
            }

            return new RegistrationLease(() =>
            {
                lock (_gate)
                {
                    _participants.Remove(id);
                }
            });
        }

        public IDisposable RegisterCancellableOperation(
            string operationId,
            ResourcePriority priority,
            long estimatedBytes,
            CancellationTokenSource cts)
        {
            ArgumentNullException.ThrowIfNull(cts);
            return RegisterCancellableOperation(
                operationId,
                priority,
                estimatedBytes,
                () =>
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });
        }

        public IDisposable RegisterCancellableOperation(
            string operationId,
            ResourcePriority priority,
            long estimatedBytes,
            Action cancelAction)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            ArgumentNullException.ThrowIfNull(cancelAction);

            int id;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                id = ++_nextRegistrationId;
                _operations[id] = new CancellableOperationEntry(id, operationId, priority, estimatedBytes, cancelAction);
            }

            return new RegistrationLease(() =>
            {
                lock (_gate)
                {
                    _operations.Remove(id);
                }
            });
        }

        public ConsolidatedMemorySnapshot GetConsolidatedSnapshot()
        {
            var budgetSnapshot = _tracker.GetSnapshot();
            SystemMemoryTelemetry telemetry;
            MemoryAdaptiveDirectives directives;
            lock (_gate)
            {
                telemetry = _lastTelemetry;
                directives = _currentDirectives;
            }

            return _ledger.BuildSnapshot(budgetSnapshot, telemetry, directives);
        }

        public MemoryAdaptiveDirectives EvaluateAndApplyPressure(CancellationToken cancellationToken = default)
        {
            lock (_evaluationGate)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int activeProjects;
                int concurrentOps;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    activeProjects = _activeProjectCount;
                    concurrentOps = _operations.Count;
                }

                var telemetry = _sensor.Capture(activeProjects, concurrentOps, _tempSpillDirectory);
                var budgetSnapshot = _tracker.GetSnapshot();
                long trackedLedgerBytes = _ledger.CurrentTrackedBytes;
                long consolidatedUsedBytes = SaturatingAdd(
                    SaturatingAdd(Math.Max(0L, budgetSnapshot.CurrentReservedBytes), trackedLedgerBytes),
                    Math.Max(0L, budgetSnapshot.PooledBufferRetainedBytes));

                long effectiveBudgetBytes = _tracker.Policy.Mode == MemoryBudgetMode.AutomaticAdaptive
                    ? ComputeAdaptiveBudgetBytes(telemetry, activeProjects, concurrentOps)
                    : _tracker.Policy.EffectiveMaxTotalMemoryBytes;

                double effectiveUtilization = ComputeEffectiveUtilization(consolidatedUsedBytes, effectiveBudgetBytes, telemetry);
                bool diskSpillAllowed = !telemetry.AvailableTempDiskBytes.HasValue
                    || telemetry.AvailableTempDiskBytes.Value >= _pressurePolicy.MinTempDiskFreeBytesForSpill;
                var now = _timeProvider.GetUtcNow();

                MemoryPressureLevel previousLevel;
                MemoryPressureLevel nextLevel;
                MemoryAdaptiveDirectives directives;
                bool levelChanged;

                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    previousLevel = _currentLevel;
                    nextLevel = EvaluateNextLevelLocked(previousLevel, effectiveUtilization, now);
                    levelChanged = nextLevel != previousLevel;
                    _currentLevel = nextLevel;
                    directives = BuildDirectives(
                        nextLevel,
                        effectiveBudgetBytes,
                        effectiveUtilization,
                        diskSpillAllowed,
                        _pressurePolicy.AllowAdaptivePreviewQualityReduction,
                        now);
                    _currentDirectives = directives;
                    _lastTelemetry = telemetry;
                }

                long? trackerBudgetOverride = _tracker.Policy.Mode == MemoryBudgetMode.AutomaticAdaptive
                    ? effectiveBudgetBytes
                    : null;
                _tracker.UpdateAdaptiveLimits(
                    trackerBudgetOverride,
                    directives.ParallelismScale,
                    directives.ShouldSpillTemporaryBuffersToDisk);

                if (_workloadCoordinator != null
                    && (levelChanged
                        || !directives.EffectiveUtilizationRatio.Equals(_lastPushedUtilization)
                        || !directives.ParallelismScale.Equals(_lastPushedParallelismScale)))
                {
                    _lastPushedUtilization = directives.EffectiveUtilizationRatio;
                    _lastPushedParallelismScale = directives.ParallelismScale;
                    _lastPushedPressureVersion = _workloadCoordinator.PushMemoryPressure(
                        directives.EffectiveUtilizationRatio,
                        directives.ParallelismScale);
                }

                ExceptionDispatchInfo? recoveryCancellation = null;
                if (nextLevel is MemoryPressureLevel.Moderate or MemoryPressureLevel.Elevated or MemoryPressureLevel.Critical)
                {
                    try
                    {
                        RunRecoveryPass(
                            nextLevel,
                            directives,
                            telemetry,
                            consolidatedUsedBytes,
                            effectiveBudgetBytes,
                            budgetSnapshot.PooledBufferRetainedBytes,
                            diskSpillAllowed,
                            cancellationToken);
                    }
                    catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                    {
                        recoveryCancellation = ExceptionDispatchInfo.Capture(ex);
                    }
                }

                if (levelChanged)
                {
                    PressureLevelChanged?.Invoke(
                        this,
                        new MemoryPressureChangedEventArgs(previousLevel, nextLevel, directives, telemetry));
                }

                recoveryCancellation?.Throw();
                return directives;
            }
        }

        private long ComputeAdaptiveBudgetBytes(SystemMemoryTelemetry telemetry, int activeProjects, int concurrentOps)
        {
            long baseLimit = telemetry.EffectiveProcessMemoryLimitBytes > 0
                ? telemetry.EffectiveProcessMemoryLimitBytes
                : telemetry.TotalPhysicalMemoryBytes;

            if (baseLimit <= 0)
            {
                return _tracker.Policy.EffectiveMaxTotalMemoryBytes;
            }

            long processPhysicalCap = (long)Math.Floor(baseLimit * _pressurePolicy.AutoBudgetPhysicalRamFraction);
            long hostPoolForProcess = SaturatingAdd(
                Math.Max(0L, telemetry.AvailablePhysicalMemoryBytes),
                Math.Max(0L, telemetry.ProcessWorkingSetBytes));
            long hostAvailableCap = telemetry.TotalPhysicalMemoryBytes > 0
                ? (long)Math.Floor(hostPoolForProcess * _pressurePolicy.AutoBudgetAvailableRamFraction)
                : processPhysicalCap;

            long candidate = Math.Min(processPhysicalCap, hostAvailableCap);

            if (telemetry.ContainerMemoryLimitBytes.HasValue && telemetry.ContainerMemoryLimitBytes.Value > 0)
            {
                long otherContainerUsage = telemetry.ContainerMemoryUsageBytes.HasValue
                    ? Math.Max(0L, telemetry.ContainerMemoryUsageBytes.Value - Math.Max(0L, telemetry.ProcessWorkingSetBytes))
                    : 0L;
                long containerPoolForProcess = Math.Max(0L, telemetry.ContainerMemoryLimitBytes.Value - otherContainerUsage);
                long containerCap = (long)Math.Floor(containerPoolForProcess * _pressurePolicy.AutoBudgetAvailableRamFraction);
                candidate = Math.Min(candidate, containerCap);
            }

            double? gpuUtilization = null;
            if (telemetry.GpuDedicatedBudgetBytes > 0L)
            {
                gpuUtilization = (double)Math.Max(0L, telemetry.GpuDedicatedUsageBytes) / telemetry.GpuDedicatedBudgetBytes;
            }
            else if (!telemetry.GpuUsesUnifiedMemory
                && telemetry.GpuBudgetBytes.HasValue
                && telemetry.GpuBudgetBytes.Value > 0L
                && telemetry.GpuUsageBytes.HasValue)
            {
                gpuUtilization = (double)Math.Max(0L, telemetry.GpuUsageBytes.Value) / telemetry.GpuBudgetBytes.Value;
            }

            if (gpuUtilization.HasValue && double.IsFinite(gpuUtilization.Value) && gpuUtilization.Value >= 0.85)
            {
                double gpuFactor = Math.Clamp(1.0 - (gpuUtilization.Value - 0.85) * 2.0, 0.50, 1.0);
                candidate = (long)Math.Floor(candidate * gpuFactor);
            }

            int extraProjects = Math.Max(0, activeProjects - 1);
            int extraOps = Math.Max(0, concurrentOps - 1);
            if (extraProjects > 0 || extraOps > 0)
            {
                double sharingPenalty = Math.Min(0.20, (extraProjects + extraOps) * 0.02);
                candidate = (long)Math.Floor(candidate * (1.0 - sharingPenalty));
            }

            long floor = Math.Min(_pressurePolicy.MinAdaptiveBudgetBytes, Math.Max(1L, processPhysicalCap));
            long bounded = Math.Max(floor, candidate);

            if (_tracker.Policy.MaxTotalMemoryBytes.HasValue)
            {
                bounded = Math.Min(bounded, _tracker.Policy.MaxTotalMemoryBytes.Value);
            }

            return Math.Max(1L, bounded);
        }

        private static double ComputeEffectiveUtilization(
            long consolidatedUsedBytes,
            long effectiveBudgetBytes,
            SystemMemoryTelemetry telemetry)
        {
            static double SanitizeNonNegative(double value) =>
                double.IsFinite(value) ? Math.Max(0.0, value) : 0.0;

            double budgetRatio = effectiveBudgetBytes > 0
                ? SanitizeNonNegative((double)consolidatedUsedBytes / effectiveBudgetBytes)
                : 0.0;
            double systemRatio = double.IsFinite(telemetry.SystemMemoryLoadPercent)
                ? Math.Clamp(telemetry.SystemMemoryLoadPercent / 100.0, 0.0, 1.0)
                : 0.0;
            double containerRatio = telemetry.IsContainerLimitActive
                && telemetry.ContainerMemoryLimitBytes.HasValue
                && telemetry.ContainerMemoryLimitBytes.Value > 0
                && telemetry.ContainerMemoryUsageBytes.HasValue
                ? SanitizeNonNegative((double)telemetry.ContainerMemoryUsageBytes.Value / telemetry.ContainerMemoryLimitBytes.Value)
                : 0.0;
            double gpuRatio = 0.0;
            if (telemetry.GpuDedicatedBudgetBytes > 0L)
            {
                gpuRatio = SanitizeNonNegative((double)Math.Max(0L, telemetry.GpuDedicatedUsageBytes) / telemetry.GpuDedicatedBudgetBytes);
            }
            else if (!telemetry.GpuUsesUnifiedMemory
                && telemetry.GpuBudgetBytes.HasValue
                && telemetry.GpuBudgetBytes.Value > 0L
                && telemetry.GpuUsageBytes.HasValue)
            {
                gpuRatio = SanitizeNonNegative((double)telemetry.GpuUsageBytes.Value / telemetry.GpuBudgetBytes.Value);
            }

            return Math.Max(Math.Max(budgetRatio, systemRatio), Math.Max(containerRatio, gpuRatio));
        }

        private MemoryPressureLevel EvaluateNextLevelLocked(
            MemoryPressureLevel current,
            double utilization,
            DateTimeOffset now)
        {
            if (!double.IsFinite(utilization) || utilization < 0.0)
            {
                utilization = 0.0;
            }

            if (utilization >= _pressurePolicy.CriticalEnterRatio)
            {
                _belowExitThresholdSince = null;
                _recoveryStartedUtc = null;
                return MemoryPressureLevel.Critical;
            }

            if (current == MemoryPressureLevel.Critical)
            {
                if (utilization > _pressurePolicy.CriticalExitRatio)
                {
                    _belowExitThresholdSince = null;
                    return MemoryPressureLevel.Critical;
                }

                if (!HasDeescalationStabilizedLocked(now))
                {
                    return MemoryPressureLevel.Critical;
                }

                if (utilization > _pressurePolicy.ElevatedExitRatio)
                {
                    return MemoryPressureLevel.Elevated;
                }

                if (utilization > _pressurePolicy.ModerateExitRatio)
                {
                    return MemoryPressureLevel.Moderate;
                }

                _recoveryStartedUtc = now;
                return MemoryPressureLevel.Recovery;
            }

            if (utilization >= _pressurePolicy.ElevatedEnterRatio)
            {
                _belowExitThresholdSince = null;
                _recoveryStartedUtc = null;
                return MemoryPressureLevel.Elevated;
            }

            if (current == MemoryPressureLevel.Elevated)
            {
                if (utilization > _pressurePolicy.ElevatedExitRatio)
                {
                    _belowExitThresholdSince = null;
                    return MemoryPressureLevel.Elevated;
                }

                if (!HasDeescalationStabilizedLocked(now))
                {
                    return MemoryPressureLevel.Elevated;
                }

                if (utilization > _pressurePolicy.ModerateExitRatio)
                {
                    return MemoryPressureLevel.Moderate;
                }

                _recoveryStartedUtc = now;
                return MemoryPressureLevel.Recovery;
            }

            if (utilization >= _pressurePolicy.ModerateEnterRatio)
            {
                _belowExitThresholdSince = null;
                _recoveryStartedUtc = null;
                return MemoryPressureLevel.Moderate;
            }

            if (current == MemoryPressureLevel.Moderate)
            {
                if (utilization > _pressurePolicy.ModerateExitRatio)
                {
                    _belowExitThresholdSince = null;
                    return MemoryPressureLevel.Moderate;
                }

                if (!HasDeescalationStabilizedLocked(now))
                {
                    return MemoryPressureLevel.Moderate;
                }

                _recoveryStartedUtc = now;
                return MemoryPressureLevel.Recovery;
            }

            if (current == MemoryPressureLevel.Recovery)
            {
                if (_pressurePolicy.RecoveryCooldownPeriod == TimeSpan.Zero)
                {
                    _recoveryStartedUtc = null;
                    return MemoryPressureLevel.Normal;
                }

                if (!_recoveryStartedUtc.HasValue)
                {
                    _recoveryStartedUtc = now;
                    return MemoryPressureLevel.Recovery;
                }

                if (now - _recoveryStartedUtc.Value >= _pressurePolicy.RecoveryCooldownPeriod)
                {
                    _recoveryStartedUtc = null;
                    return MemoryPressureLevel.Normal;
                }

                return MemoryPressureLevel.Recovery;
            }

            return MemoryPressureLevel.Normal;
        }

        private bool HasDeescalationStabilizedLocked(DateTimeOffset now)
        {
            if (_pressurePolicy.DeescalationStabilizationPeriod == TimeSpan.Zero)
            {
                _belowExitThresholdSince = null;
                return true;
            }

            if (!_belowExitThresholdSince.HasValue)
            {
                _belowExitThresholdSince = now;
                return false;
            }

            if (now - _belowExitThresholdSince.Value >= _pressurePolicy.DeescalationStabilizationPeriod)
            {
                _belowExitThresholdSince = null;
                return true;
            }

            return false;
        }

        private static MemoryAdaptiveDirectives BuildDirectives(
            MemoryPressureLevel level,
            long effectiveBudgetBytes,
            double effectiveUtilization,
            bool diskSpillAllowed,
            bool allowAdaptivePreviewQualityReduction,
            DateTimeOffset now)
        {
            return level switch
            {
                MemoryPressureLevel.Moderate => new MemoryAdaptiveDirectives(
                    level,
                    ModerateActions,
                    ParallelismScale: 0.85,
                    PrefetchScale: 0.50,
                    AllowSpeculativeOperations: true,
                    ShouldSpillTemporaryBuffersToDisk: false,
                    SuspendSecondaryTasks: false,
                    DeferUnnecessaryMaterializations: false,
                    effectiveBudgetBytes,
                    effectiveUtilization,
                    now,
                    allowAdaptivePreviewQualityReduction),
                MemoryPressureLevel.Elevated => new MemoryAdaptiveDirectives(
                    level,
                    ElevatedBaseActions | (diskSpillAllowed ? MemoryRecoveryAction.MigrateTempBuffersToDiskSpill : MemoryRecoveryAction.None),
                    ParallelismScale: 0.50,
                    PrefetchScale: 0.25,
                    AllowSpeculativeOperations: false,
                    ShouldSpillTemporaryBuffersToDisk: diskSpillAllowed,
                    SuspendSecondaryTasks: false,
                    DeferUnnecessaryMaterializations: false,
                    effectiveBudgetBytes,
                    effectiveUtilization,
                    now,
                    allowAdaptivePreviewQualityReduction),
                MemoryPressureLevel.Critical => new MemoryAdaptiveDirectives(
                    level,
                    CriticalBaseActions | (diskSpillAllowed ? MemoryRecoveryAction.MigrateTempBuffersToDiskSpill : MemoryRecoveryAction.None),
                    ParallelismScale: 0.25,
                    PrefetchScale: 0.0,
                    AllowSpeculativeOperations: false,
                    ShouldSpillTemporaryBuffersToDisk: diskSpillAllowed,
                    SuspendSecondaryTasks: true,
                    DeferUnnecessaryMaterializations: true,
                    effectiveBudgetBytes,
                    effectiveUtilization,
                    now,
                    allowAdaptivePreviewQualityReduction),
                MemoryPressureLevel.Recovery => new MemoryAdaptiveDirectives(
                    level,
                    RecoveryActions,
                    ParallelismScale: 0.65,
                    PrefetchScale: 0.35,
                    AllowSpeculativeOperations: false,
                    ShouldSpillTemporaryBuffersToDisk: false,
                    SuspendSecondaryTasks: false,
                    DeferUnnecessaryMaterializations: false,
                    effectiveBudgetBytes,
                    effectiveUtilization,
                    now,
                    allowAdaptivePreviewQualityReduction),
                _ => new MemoryAdaptiveDirectives(
                    MemoryPressureLevel.Normal,
                    MemoryRecoveryAction.None,
                    ParallelismScale: 1.0,
                    PrefetchScale: 1.0,
                    AllowSpeculativeOperations: true,
                    ShouldSpillTemporaryBuffersToDisk: false,
                    SuspendSecondaryTasks: false,
                    DeferUnnecessaryMaterializations: false,
                    effectiveBudgetBytes,
                    effectiveUtilization,
                    now,
                    allowAdaptivePreviewQualityReduction)
            };
        }

        private void RunRecoveryPass(
            MemoryPressureLevel level,
            MemoryAdaptiveDirectives directives,
            SystemMemoryTelemetry telemetry,
            long consolidatedUsedBytes,
            long effectiveBudgetBytes,
            long pooledRetainedBytes,
            bool diskSpillAllowed,
            CancellationToken cancellationToken)
        {
            double cacheRetentionFactor = level switch
            {
                MemoryPressureLevel.Moderate => 0.75,
                MemoryPressureLevel.Elevated => 0.25,
                MemoryPressureLevel.Critical => 0.0,
                _ => 1.0
            };

            long targetHeadroomBytes = (long)Math.Floor(effectiveBudgetBytes * _pressurePolicy.ModerateExitRatio);
            long targetToReclaim = Math.Max(0L, consolidatedUsedBytes - targetHeadroomBytes);
            long poolTargetRetained = level == MemoryPressureLevel.Critical
                ? 0L
                : (long)Math.Floor(Math.Max(0L, pooledRetainedBytes) * cacheRetentionFactor);

            long totalReclaimed = _tracker.TrimReadBufferPool(poolTargetRetained);
            int totalItemsEvicted = 0;
            int totalPinnedSkipped = 0;
            int participantsInvoked = 0;
            int operationsCancelled = 0;
            MemoryRecoveryAction executedActions = totalReclaimed > 0
                ? MemoryRecoveryAction.ShrinkUnusedCaches
                : MemoryRecoveryAction.None;

            List<IMemoryRecoveryParticipant> orderedParticipants;
            lock (_gate)
            {
                orderedParticipants = new List<IMemoryRecoveryParticipant>(_participants.Values);
            }

            orderedParticipants.Sort(static (a, b) => a.Priority.CompareTo(b.Priority));

            try
            {
                foreach (var participant in orderedParticipants)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MemoryRecoveryAction matchedActions = directives.ActiveActions & participant.SupportedActions;
                    if (matchedActions == MemoryRecoveryAction.None)
                    {
                        continue;
                    }

                    long remainingTarget = Math.Max(0L, targetToReclaim - totalReclaimed);
                    var context = new MemoryRecoveryContext(
                        level,
                        matchedActions,
                        remainingTarget,
                        cacheRetentionFactor,
                        diskSpillAllowed,
                        cancellationToken);

                    try
                    {
                        var result = participant.ExecuteRecovery(context);
                        participantsInvoked++;
                        executedActions |= matchedActions;
                        totalReclaimed = SaturatingAdd(totalReclaimed, Math.Max(0L, result.ReclaimedBytes));
                        totalItemsEvicted += Math.Max(0, result.ItemsEvicted);
                        totalPinnedSkipped += Math.Max(0, result.SkippedPinnedItems);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Memory recovery participant '{participant.Name}' failed: {ex.Message}");
                    }
                }

                if (level == MemoryPressureLevel.Critical)
                {
                    long remainingUsed = Math.Max(0L, consolidatedUsedBytes - totalReclaimed);
                    long criticalCeiling = (long)Math.Floor(effectiveBudgetBytes * _pressurePolicy.CriticalEnterRatio);
                    double remainingEffectiveUtil = ComputeEffectiveUtilization(remainingUsed, effectiveBudgetBytes, telemetry);
                    if (effectiveBudgetBytes <= 0
                        || remainingUsed >= criticalCeiling
                        || remainingEffectiveUtil >= _pressurePolicy.CriticalEnterRatio)
                    {
                        long bytesToFree = Math.Max(0L, remainingUsed - targetHeadroomBytes);
                        operationsCancelled = CancelEligibleOperations(bytesToFree);
                        if (operationsCancelled > 0)
                        {
                            executedActions |= MemoryRecoveryAction.CancelIncompatibleOperations;
                        }
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    _lastRecoverySummary = new MemoryRecoveryPassSummary(
                        level,
                        executedActions,
                        totalReclaimed,
                        totalItemsEvicted,
                        totalPinnedSkipped,
                        operationsCancelled,
                        participantsInvoked);
                }
            }
        }

        private int CancelEligibleOperations(long bytesToFree)
        {
            List<CancellableOperationEntry> eligible;
            lock (_gate)
            {
                eligible = new List<CancellableOperationEntry>();
                foreach (var entry in _operations.Values)
                {
                    if (!entry.Cancelled && entry.Priority <= ResourcePriority.BackgroundProcessing)
                    {
                        eligible.Add(entry);
                    }
                }
            }

            eligible.Sort(static (a, b) =>
            {
                int priorityCmp = a.Priority.CompareTo(b.Priority);
                if (priorityCmp != 0)
                {
                    return priorityCmp;
                }

                return b.EstimatedBytes.CompareTo(a.EstimatedBytes);
            });

            int cancelled = 0;
            long estimatedFreed = 0;
            foreach (var entry in eligible)
            {
                if (cancelled > 0 && bytesToFree > 0 && estimatedFreed >= bytesToFree)
                {
                    break;
                }

                bool shouldCancel;
                lock (_gate)
                {
                    if (entry.Cancelled || !_operations.ContainsKey(entry.Id))
                    {
                        shouldCancel = false;
                    }
                    else
                    {
                        entry.Cancelled = true;
                        shouldCancel = true;
                    }
                }

                if (!shouldCancel)
                {
                    continue;
                }

                try
                {
                    entry.CancelAction();
                    cancelled++;
                    estimatedFreed = SaturatingAdd(estimatedFreed, entry.EstimatedBytes);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to cancel memory-incompatible operation '{entry.OperationId}': {ex.Message}");
                }
            }

            return cancelled;
        }

        public void Dispose()
        {
            long versionToReset = 0;
            lock (_evaluationGate)
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    _participants.Clear();
                    _operations.Clear();
                }

                versionToReset = _lastPushedPressureVersion;
                _lastPushedPressureVersion = 0;

                if (_attachedCoordinatorToTracker)
                {
                    _tracker.DetachWorkloadCoordinatorIfMatches(_workloadCoordinator);
                }

                if (versionToReset > 0)
                {
                    _workloadCoordinator?.ResetMemoryPressureIfCurrent(versionToReset);
                }
            }

            if (_ownsTracker)
            {
                _tracker.Dispose();
            }
        }

        private static long SaturatingAdd(long a, long b)
        {
            if (b <= 0)
            {
                return a;
            }

            return a > long.MaxValue - b ? long.MaxValue : a + b;
        }
    }
}
