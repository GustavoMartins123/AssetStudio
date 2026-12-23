#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio
{
    public enum MemoryBudgetMode
    {
        Manual = 0,
        AutomaticAdaptive = 1
    }

    public enum ResourcePriority
    {
        Speculative = 0,
        Prefetch = 1,
        BackgroundProcessing = 2,
        ExplicitOperation = 3,
        VisibleScene = 4,
        ForegroundPreview = 5,
        ActiveInteraction = 6
    }

    public static class ResourcePriorityExtensions
    {
        public static WorkPriority ToWorkPriority(this ResourcePriority priority) =>
            priority >= ResourcePriority.ExplicitOperation
                ? WorkPriority.Interactive
                : WorkPriority.Batch;

        public static ResourcePriority FromWorkPriority(WorkPriority priority) =>
            priority == WorkPriority.Interactive
                ? ResourcePriority.ActiveInteraction
                : ResourcePriority.BackgroundProcessing;
    }

    public enum MemoryPressureLevel
    {
        Normal = 0,
        Moderate = 1,
        Elevated = 2,
        Critical = 3,
        Recovery = 4
    }

    [Flags]
    public enum MemoryRecoveryAction
    {
        None = 0,
        DiscardExpiredEntries = 1 << 0,
        ShrinkUnusedCaches = 1 << 1,
        UnloadInactivePreviews = 1 << 2,
        ReleaseOffViewportThumbnails = 1 << 3,
        RemoveUnreferencedGraphicsResources = 1 << 4,
        ReducePrefetch = 1 << 5,
        ReduceParallelism = 1 << 6,
        ReduceSpeculativeOperations = 1 << 7,
        MigrateTempBuffersToDiskSpill = 1 << 8,
        SuspendSecondaryTasks = 1 << 9,
        DeferUnnecessaryMaterializations = 1 << 10,
        CancelIncompatibleOperations = 1 << 11
    }

    public sealed record MemoryPressurePolicy
    {
        private readonly double _moderateEnterRatio = 0.65;
        private readonly double _moderateExitRatio = 0.55;
        private readonly double _elevatedEnterRatio = 0.78;
        private readonly double _elevatedExitRatio = 0.68;
        private readonly double _criticalEnterRatio = 0.90;
        private readonly double _criticalExitRatio = 0.80;
        private readonly TimeSpan _deescalationStabilizationPeriod = TimeSpan.FromSeconds(5);
        private readonly TimeSpan _recoveryCooldownPeriod = TimeSpan.FromSeconds(8);
        private readonly long _minTempDiskFreeBytesForSpill = 256L * 1024 * 1024;
        private readonly double _autoBudgetPhysicalRamFraction = 0.50;
        private readonly double _autoBudgetAvailableRamFraction = 0.75;
        private readonly long _minAdaptiveBudgetBytes = 64L * 1024 * 1024;
        private readonly bool _allowAdaptivePreviewQualityReduction;

        public static MemoryPressurePolicy Default { get; } = new();

        public double ModerateEnterRatio
        {
            get => _moderateEnterRatio;
            init => _moderateEnterRatio = ValidateRatio(value, nameof(ModerateEnterRatio));
        }

        public double ModerateExitRatio
        {
            get => _moderateExitRatio;
            init => _moderateExitRatio = ValidateRatio(value, nameof(ModerateExitRatio));
        }

        public double ElevatedEnterRatio
        {
            get => _elevatedEnterRatio;
            init => _elevatedEnterRatio = ValidateRatio(value, nameof(ElevatedEnterRatio));
        }

        public double ElevatedExitRatio
        {
            get => _elevatedExitRatio;
            init => _elevatedExitRatio = ValidateRatio(value, nameof(ElevatedExitRatio));
        }

        public double CriticalEnterRatio
        {
            get => _criticalEnterRatio;
            init => _criticalEnterRatio = ValidateRatio(value, nameof(CriticalEnterRatio));
        }

        public double CriticalExitRatio
        {
            get => _criticalExitRatio;
            init => _criticalExitRatio = ValidateRatio(value, nameof(CriticalExitRatio));
        }

        public TimeSpan DeescalationStabilizationPeriod
        {
            get => _deescalationStabilizationPeriod;
            init => _deescalationStabilizationPeriod = ValidateNonNegativeDuration(value, nameof(DeescalationStabilizationPeriod));
        }

        public TimeSpan RecoveryCooldownPeriod
        {
            get => _recoveryCooldownPeriod;
            init => _recoveryCooldownPeriod = ValidateNonNegativeDuration(value, nameof(RecoveryCooldownPeriod));
        }

        public long MinTempDiskFreeBytesForSpill
        {
            get => _minTempDiskFreeBytesForSpill;
            init
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(MinTempDiskFreeBytesForSpill), value, "Minimum temp disk free bytes cannot be negative.");
                }
                _minTempDiskFreeBytesForSpill = value;
            }
        }

        public double AutoBudgetPhysicalRamFraction
        {
            get => _autoBudgetPhysicalRamFraction;
            init => _autoBudgetPhysicalRamFraction = ValidateFractionInclusive(value, nameof(AutoBudgetPhysicalRamFraction));
        }

        public double AutoBudgetAvailableRamFraction
        {
            get => _autoBudgetAvailableRamFraction;
            init => _autoBudgetAvailableRamFraction = ValidateFractionInclusive(value, nameof(AutoBudgetAvailableRamFraction));
        }

        public long MinAdaptiveBudgetBytes
        {
            get => _minAdaptiveBudgetBytes;
            init
            {
                if (value <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(MinAdaptiveBudgetBytes), value, "Minimum adaptive budget bytes must be greater than zero.");
                }
                _minAdaptiveBudgetBytes = value;
            }
        }

        public bool AllowAdaptivePreviewQualityReduction
        {
            get => _allowAdaptivePreviewQualityReduction;
            init => _allowAdaptivePreviewQualityReduction = value;
        }

        public void Validate()
        {
            if (!(_moderateExitRatio < _moderateEnterRatio))
            {
                throw new ArgumentException("ModerateExitRatio must be strictly less than ModerateEnterRatio.");
            }

            if (!(_elevatedExitRatio < _elevatedEnterRatio))
            {
                throw new ArgumentException("ElevatedExitRatio must be strictly less than ElevatedEnterRatio.");
            }

            if (!(_criticalExitRatio < _criticalEnterRatio))
            {
                throw new ArgumentException("CriticalExitRatio must be strictly less than CriticalEnterRatio.");
            }

            if (!(_moderateEnterRatio < _elevatedEnterRatio && _elevatedEnterRatio < _criticalEnterRatio))
            {
                throw new ArgumentException("Enter thresholds must be strictly ascending: Moderate < Elevated < Critical.");
            }

            if (!(_moderateExitRatio < _elevatedExitRatio && _elevatedExitRatio < _criticalExitRatio))
            {
                throw new ArgumentException("Exit thresholds must be strictly ascending: Moderate < Elevated < Critical.");
            }
        }

        private static double ValidateRatio(double value, string paramName)
        {
            if (!double.IsFinite(value) || value <= 0.0 || value >= 1.0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be strictly between 0 and 1.");
            }

            return value;
        }

        private static double ValidateFractionInclusive(double value, string paramName)
        {
            if (!double.IsFinite(value) || value <= 0.0 || value > 1.0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be in (0, 1].");
            }

            return value;
        }

        private static TimeSpan ValidateNonNegativeDuration(TimeSpan value, string paramName)
        {
            if (value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} cannot be negative.");
            }

            return value;
        }
    }

    public sealed record SystemMemoryTelemetry(
        long TotalPhysicalMemoryBytes,
        long AvailablePhysicalMemoryBytes,
        long EffectiveProcessMemoryLimitBytes,
        long? ContainerMemoryLimitBytes,
        long? ContainerMemoryUsageBytes,
        bool IsContainerLimitActive,
        double SystemMemoryLoadPercent,
        long ProcessWorkingSetBytes,
        long OtherApplicationsMemoryBytes,
        long? AvailableTempDiskBytes,
        long? GpuBudgetBytes,
        long? GpuUsageBytes,
        int ActiveProjectCount,
        int ConcurrentOperationCount,
        DateTimeOffset CapturedUtc,
        bool GpuUsesUnifiedMemory = false,
        long GpuDedicatedBudgetBytes = 0,
        long GpuDedicatedUsageBytes = 0,
        long GpuSharedHostUsageBytes = 0,
        IReadOnlyList<GpuDeviceMemorySnapshot>? GpuDevices = null,
        long GpuUmaOverlapBytes = 0);

    public sealed record MemoryRecoveryContext(
        MemoryPressureLevel PressureLevel,
        MemoryRecoveryAction Actions,
        long TargetBytesToReclaim,
        double CacheRetentionFactor,
        bool DiskSpillAllowed,
        CancellationToken CancellationToken);

    public sealed record MemoryRecoveryResult(
        long ReclaimedBytes,
        int ItemsEvicted,
        int SkippedPinnedItems,
        bool SpilledToDisk);

    public interface IMemoryRecoveryParticipant
    {
        string Name { get; }
        MemoryBudgetCategory Category { get; }
        ResourcePriority Priority { get; }
        MemoryRecoveryAction SupportedActions { get; }
        MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context);
    }

    public sealed record MemoryAdaptiveDirectives(
        MemoryPressureLevel PressureLevel,
        MemoryRecoveryAction ActiveActions,
        double ParallelismScale,
        double PrefetchScale,
        bool AllowSpeculativeOperations,
        bool ShouldSpillTemporaryBuffersToDisk,
        bool SuspendSecondaryTasks,
        bool DeferUnnecessaryMaterializations,
        long EffectiveAdaptiveBudgetBytes,
        double EffectiveUtilizationRatio,
        DateTimeOffset EvaluatedUtc,
        bool AllowAdaptivePreviewQualityReduction = false);

    public sealed record MemoryPressureChangedEventArgs(
        MemoryPressureLevel PreviousLevel,
        MemoryPressureLevel CurrentLevel,
        MemoryAdaptiveDirectives Directives,
        SystemMemoryTelemetry Telemetry);

    public sealed record MemoryRecoveryPassSummary(
        MemoryPressureLevel Level,
        MemoryRecoveryAction ExecutedActions,
        long TotalReclaimedBytes,
        int TotalItemsEvicted,
        int TotalPinnedSkipped,
        int OperationsCancelled,
        int ParticipantsInvoked);

    public readonly record struct ResourceAccountingKey(string Scope, string ResourceId);

    public sealed record TrackedResourceSnapshot(
        ResourceAccountingKey Key,
        MemoryBudgetCategory Category,
        ResourcePriority EffectivePriority,
        long ByteSize,
        int RefCount,
        int PinCount,
        long LastAccessTicks);

    public sealed record ConsolidatedCategoryBreakdown(
        MemoryBudgetCategory Category,
        long BudgetBytes,
        long ReservedLeaseBytes,
        long DeduplicatedLedgerBytes,
        long RetainedPoolBytes,
        long TotalBytes,
        int ActiveLeases,
        int TrackedResourceCount,
        int PinnedResourceCount);

    public sealed record ConsolidatedMemorySnapshot(
        long EffectiveBudgetBytes,
        long TotalReservedLeaseBytes,
        long TotalDeduplicatedLedgerBytes,
        long TotalRetainedPoolBytes,
        long TotalConsolidatedBytes,
        long AvoidedDoubleCountBytes,
        int TrackedResourceCount,
        int PinnedResourceCount,
        SystemMemoryTelemetry SystemTelemetry,
        MemoryAdaptiveDirectives Directives,
        IReadOnlyDictionary<MemoryBudgetCategory, ConsolidatedCategoryBreakdown> CategoryBreakdowns,
        long DedicatedVramUsedBytes = 0,
        long SharedHostGpuBytes = 0,
        long UmaAvoidedDoubleCountBytes = 0);
}
