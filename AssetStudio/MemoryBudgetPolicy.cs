#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio
{
    /// <summary>
    /// Memory accounting category for configurable runtime budgets.
    /// </summary>
    public enum MemoryBudgetCategory
    {
        ReadBufferPool = 0,
        TemporaryBuffers = ReadBufferPool,
        Decompression = 1,
        DecompressedData = Decompression,
        Preview = 2,
        Export = 3,
        Exports = Export,
        Metadata = 4,
        Indices = 5,
        Indexes = Indices,
        DependencyGraphs = 6,
        Textures = 7,
        Meshes = 8,
        Geometry = Meshes,
        Animations = 9,
        Audio = 10,
        Video = 11,
        Shaders = 12,
        Scenes = 13,
        Scene3D = Scenes,
        Thumbnails = 14,
        GpuUploadStaging = 15,
        GpuResources = 16,
        GraphicsResources = GpuResources,
        BackgroundTasks = 17,
        Extensions = 18,
        TypeTrees = 19,
        MaterializedObjects = 20,
        Edits = 21,
        NativeResources = 22
    }

    public static class MemoryBudgetCategories
    {
        public const int DistinctCount = 23;

        public static IReadOnlyList<MemoryBudgetCategory> AllDistinct { get; } = Array.AsReadOnly(new[]
        {
            MemoryBudgetCategory.ReadBufferPool,
            MemoryBudgetCategory.Decompression,
            MemoryBudgetCategory.Preview,
            MemoryBudgetCategory.Export,
            MemoryBudgetCategory.Metadata,
            MemoryBudgetCategory.Indices,
            MemoryBudgetCategory.DependencyGraphs,
            MemoryBudgetCategory.Textures,
            MemoryBudgetCategory.Meshes,
            MemoryBudgetCategory.Animations,
            MemoryBudgetCategory.Audio,
            MemoryBudgetCategory.Video,
            MemoryBudgetCategory.Shaders,
            MemoryBudgetCategory.Scenes,
            MemoryBudgetCategory.Thumbnails,
            MemoryBudgetCategory.GpuUploadStaging,
            MemoryBudgetCategory.GpuResources,
            MemoryBudgetCategory.BackgroundTasks,
            MemoryBudgetCategory.Extensions,
            MemoryBudgetCategory.TypeTrees,
            MemoryBudgetCategory.MaterializedObjects,
            MemoryBudgetCategory.Edits,
            MemoryBudgetCategory.NativeResources
        });

        internal static double GetDefaultAdaptiveFraction(MemoryBudgetCategory category) => category switch
        {
            MemoryBudgetCategory.ReadBufferPool => 0.25,
            MemoryBudgetCategory.Decompression => 0.50,
            MemoryBudgetCategory.Preview => 0.35,
            MemoryBudgetCategory.Export => 0.50,
            MemoryBudgetCategory.Metadata => 0.25,
            MemoryBudgetCategory.Indices => 0.25,
            MemoryBudgetCategory.DependencyGraphs => 0.20,
            MemoryBudgetCategory.Textures => 0.50,
            MemoryBudgetCategory.Meshes => 0.40,
            MemoryBudgetCategory.Animations => 0.25,
            MemoryBudgetCategory.Audio => 0.25,
            MemoryBudgetCategory.Video => 0.35,
            MemoryBudgetCategory.Shaders => 0.25,
            MemoryBudgetCategory.Scenes => 0.40,
            MemoryBudgetCategory.Thumbnails => 0.15,
            MemoryBudgetCategory.GpuUploadStaging => 0.25,
            MemoryBudgetCategory.GpuResources => 0.50,
            MemoryBudgetCategory.BackgroundTasks => 0.25,
            MemoryBudgetCategory.Extensions => 0.25,
            MemoryBudgetCategory.TypeTrees => 0.25,
            MemoryBudgetCategory.MaterializedObjects => 0.40,
            MemoryBudgetCategory.Edits => 0.25,
            MemoryBudgetCategory.NativeResources => 0.40,
            _ => 1.0
        };
    }

    /// <summary>
    /// Scheduling priority lane used to keep interactive operations responsive ahead of background batch work.
    /// </summary>
    public enum WorkPriority
    {
        Batch = 0,
        Interactive = 1
    }

    /// <summary>
    /// Independent concurrency lane regulated by <see cref="MemoryBudgetTracker"/>.
    /// </summary>
    public enum ConcurrencyLane
    {
        Cpu = 0,
        Io = 1
    }

    /// <summary>
    /// Immutable, validated resource policy specifying memory budgets per subsystem and independent
    /// concurrency caps for CPU, I/O, and concurrent memory leases.
    /// </summary>
    public sealed class MemoryBudgetPolicy
    {
        public const long DefaultMaxDecompressionMemoryBytes = 512L * 1024 * 1024;
        public const long DefaultMaxReadBufferPoolBytes = 128L * 1024 * 1024;
        public const long DefaultMaxPreviewMemoryBytes = 256L * 1024 * 1024;
        public const long DefaultMaxExportMemoryBytes = 512L * 1024 * 1024;
        public const long DefaultMaxPooledBufferBytes = 64L * 1024 * 1024;
        public const int DefaultInteractiveBurstFairnessLimit = 8;

        public static int DefaultMaxCpuConcurrency => Math.Clamp(Environment.ProcessorCount, 1, 16);
        public static int DefaultMaxIoConcurrency => Math.Clamp(Environment.ProcessorCount, 1, 8);
        public static int DefaultMaxMemoryConcurrentLeases => Math.Clamp(Environment.ProcessorCount * 2, 2, 32);

        private readonly long _maxDecompressionMemoryBytes = DefaultMaxDecompressionMemoryBytes;
        private readonly long _maxReadBufferPoolBytes = DefaultMaxReadBufferPoolBytes;
        private readonly long _maxPreviewMemoryBytes = DefaultMaxPreviewMemoryBytes;
        private readonly long _maxExportMemoryBytes = DefaultMaxExportMemoryBytes;
        private readonly bool _hasExplicitDecompressionBudget;
        private readonly bool _hasExplicitReadBufferPoolBudget;
        private readonly bool _hasExplicitPreviewBudget;
        private readonly bool _hasExplicitExportBudget;
        private readonly long? _maxTotalMemoryBytes;
        private readonly long _maxPooledBufferBytes = DefaultMaxPooledBufferBytes;
        private readonly int _maxCpuConcurrency = DefaultMaxCpuConcurrency;
        private readonly int _maxIoConcurrency = DefaultMaxIoConcurrency;
        private readonly int _maxMemoryConcurrentLeases = DefaultMaxMemoryConcurrentLeases;
        private readonly int _interactiveBurstFairnessLimit = DefaultInteractiveBurstFairnessLimit;
        private readonly MemoryBudgetMode _mode = MemoryBudgetMode.Manual;
        private readonly IReadOnlyDictionary<MemoryBudgetCategory, long>? _extendedCategoryBudgets;

        public static MemoryBudgetPolicy Default { get; } = new();

        public MemoryBudgetPolicy()
        {
        }

        private MemoryBudgetPolicy(
            MemoryBudgetMode mode,
            long maxDecompressionMemoryBytes,
            bool hasExplicitDecompressionBudget,
            long maxReadBufferPoolBytes,
            bool hasExplicitReadBufferPoolBudget,
            long maxPreviewMemoryBytes,
            bool hasExplicitPreviewBudget,
            long maxExportMemoryBytes,
            bool hasExplicitExportBudget,
            long? maxTotalMemoryBytes,
            long maxPooledBufferBytes,
            int maxCpuConcurrency,
            int maxIoConcurrency,
            int maxMemoryConcurrentLeases,
            int interactiveBurstFairnessLimit,
            IReadOnlyDictionary<MemoryBudgetCategory, long>? extendedCategoryBudgets)
        {
            _mode = Enum.IsDefined(mode)
                ? mode
                : throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown memory budget mode.");
            _maxDecompressionMemoryBytes = ValidatePositive(maxDecompressionMemoryBytes, nameof(MaxDecompressionMemoryBytes));
            _hasExplicitDecompressionBudget = hasExplicitDecompressionBudget;
            _maxReadBufferPoolBytes = ValidatePositive(maxReadBufferPoolBytes, nameof(MaxReadBufferPoolBytes));
            _hasExplicitReadBufferPoolBudget = hasExplicitReadBufferPoolBudget;
            _maxPreviewMemoryBytes = ValidatePositive(maxPreviewMemoryBytes, nameof(MaxPreviewMemoryBytes));
            _hasExplicitPreviewBudget = hasExplicitPreviewBudget;
            _maxExportMemoryBytes = ValidatePositive(maxExportMemoryBytes, nameof(MaxExportMemoryBytes));
            _hasExplicitExportBudget = hasExplicitExportBudget;
            _maxTotalMemoryBytes = maxTotalMemoryBytes.HasValue
                ? ValidatePositive(maxTotalMemoryBytes.Value, nameof(MaxTotalMemoryBytes))
                : null;
            _maxPooledBufferBytes = ValidatePositive(maxPooledBufferBytes, nameof(MaxPooledBufferBytes));
            _maxCpuConcurrency = ValidatePositive(maxCpuConcurrency, nameof(MaxCpuConcurrency));
            _maxIoConcurrency = ValidatePositive(maxIoConcurrency, nameof(MaxIoConcurrency));
            _maxMemoryConcurrentLeases = ValidatePositive(maxMemoryConcurrentLeases, nameof(MaxMemoryConcurrentLeases));
            _interactiveBurstFairnessLimit = ValidatePositive(interactiveBurstFairnessLimit, nameof(InteractiveBurstFairnessLimit));
            _extendedCategoryBudgets = CopyAndValidateExtendedBudgets(extendedCategoryBudgets);
        }

        public MemoryBudgetMode Mode
        {
            get => _mode;
            init => _mode = Enum.IsDefined(value)
                ? value
                : throw new ArgumentOutOfRangeException(nameof(Mode), value, "Unknown memory budget mode.");
        }

        public IReadOnlyDictionary<MemoryBudgetCategory, long>? ExtendedCategoryBudgets
        {
            get => _extendedCategoryBudgets;
            init => _extendedCategoryBudgets = CopyAndValidateExtendedBudgets(value);
        }

        public long MaxDecompressionMemoryBytes
        {
            get => _maxDecompressionMemoryBytes;
            init
            {
                _maxDecompressionMemoryBytes = ValidatePositive(value, nameof(MaxDecompressionMemoryBytes));
                _hasExplicitDecompressionBudget = true;
            }
        }

        public long MaxReadBufferPoolBytes
        {
            get => _maxReadBufferPoolBytes;
            init
            {
                _maxReadBufferPoolBytes = ValidatePositive(value, nameof(MaxReadBufferPoolBytes));
                _hasExplicitReadBufferPoolBudget = true;
            }
        }

        public long MaxPreviewMemoryBytes
        {
            get => _maxPreviewMemoryBytes;
            init
            {
                _maxPreviewMemoryBytes = ValidatePositive(value, nameof(MaxPreviewMemoryBytes));
                _hasExplicitPreviewBudget = true;
            }
        }

        public long MaxExportMemoryBytes
        {
            get => _maxExportMemoryBytes;
            init
            {
                _maxExportMemoryBytes = ValidatePositive(value, nameof(MaxExportMemoryBytes));
                _hasExplicitExportBudget = true;
            }
        }

        /// <summary>
        /// Optional aggregate ceiling across all memory categories. When null, the effective total budget
        /// equals the sum of the four category budgets (clamped safely against 64-bit overflow).
        /// </summary>
        public long? MaxTotalMemoryBytes
        {
            get => _maxTotalMemoryBytes;
            init => _maxTotalMemoryBytes = value.HasValue
                ? ValidatePositive(value.Value, nameof(MaxTotalMemoryBytes))
                : null;
        }

        public long MaxPooledBufferBytes
        {
            get => _maxPooledBufferBytes;
            init => _maxPooledBufferBytes = ValidatePositive(value, nameof(MaxPooledBufferBytes));
        }

        public int MaxCpuConcurrency
        {
            get => _maxCpuConcurrency;
            init => _maxCpuConcurrency = ValidatePositive(value, nameof(MaxCpuConcurrency));
        }

        public int MaxIoConcurrency
        {
            get => _maxIoConcurrency;
            init => _maxIoConcurrency = ValidatePositive(value, nameof(MaxIoConcurrency));
        }

        public int MaxMemoryConcurrentLeases
        {
            get => _maxMemoryConcurrentLeases;
            init => _maxMemoryConcurrentLeases = ValidatePositive(value, nameof(MaxMemoryConcurrentLeases));
        }

        /// <summary>
        /// Maximum number of consecutive interactive grants admitted while batch waiters are pending
        /// before admitting one batch waiter to guarantee bounded non-starvation.
        /// </summary>
        public int InteractiveBurstFairnessLimit
        {
            get => _interactiveBurstFairnessLimit;
            init => _interactiveBurstFairnessLimit = ValidatePositive(value, nameof(InteractiveBurstFairnessLimit));
        }

        public long EffectiveMaxTotalMemoryBytes
        {
            get
            {
                if (_maxTotalMemoryBytes.HasValue)
                {
                    return _maxTotalMemoryBytes.Value;
                }

                long sum = SaturatingAdd(
                    GetCategoryBudgetBytes(MemoryBudgetCategory.Decompression),
                    GetCategoryBudgetBytes(MemoryBudgetCategory.ReadBufferPool));
                sum = SaturatingAdd(sum, GetCategoryBudgetBytes(MemoryBudgetCategory.Preview));
                return SaturatingAdd(sum, GetCategoryBudgetBytes(MemoryBudgetCategory.Export));
            }
        }

        public long GetCategoryBudgetBytes(MemoryBudgetCategory category)
        {
            if ((int)category < 0 || (int)category >= MemoryBudgetCategories.DistinctCount)
            {
                throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown memory budget category.");
            }

            if (_extendedCategoryBudgets != null && _extendedCategoryBudgets.TryGetValue(category, out long overrideBudget))
            {
                return overrideBudget;
            }

            return category switch
            {
                MemoryBudgetCategory.ReadBufferPool => _maxReadBufferPoolBytes,
                MemoryBudgetCategory.Decompression => _maxDecompressionMemoryBytes,
                MemoryBudgetCategory.Preview => _maxPreviewMemoryBytes,
                MemoryBudgetCategory.Export => _maxExportMemoryBytes,
                MemoryBudgetCategory.Thumbnails => Math.Max(1L, (long)Math.Floor(EffectiveMaxTotalMemoryBytes * MemoryBudgetCategories.GetDefaultAdaptiveFraction(MemoryBudgetCategory.Thumbnails))),
                _ => EffectiveMaxTotalMemoryBytes
            };
        }

        internal bool HasExplicitCategoryBudget(MemoryBudgetCategory category)
        {
            if (_extendedCategoryBudgets != null && _extendedCategoryBudgets.ContainsKey(category))
            {
                return true;
            }

            if (_mode == MemoryBudgetMode.Manual)
            {
                return category is MemoryBudgetCategory.ReadBufferPool
                    or MemoryBudgetCategory.Decompression
                    or MemoryBudgetCategory.Preview
                    or MemoryBudgetCategory.Export;
            }

            return category switch
            {
                MemoryBudgetCategory.ReadBufferPool => _hasExplicitReadBufferPoolBudget,
                MemoryBudgetCategory.Decompression => _hasExplicitDecompressionBudget,
                MemoryBudgetCategory.Preview => _hasExplicitPreviewBudget,
                MemoryBudgetCategory.Export => _hasExplicitExportBudget,
                _ => false
            };
        }

        public long GetEffectiveCategoryCapBytes(MemoryBudgetCategory category) =>
            Math.Min(GetCategoryBudgetBytes(category), EffectiveMaxTotalMemoryBytes);

        public static MemoryBudgetPolicy CreateAdaptive(
            long? maxTotalMemoryBytes = null,
            long? maxDecompressionMemoryBytes = null,
            long? maxReadBufferPoolBytes = null,
            long? maxPreviewMemoryBytes = null,
            long? maxExportMemoryBytes = null,
            long? maxPooledBufferBytes = null,
            int? maxCpuConcurrency = null,
            int? maxIoConcurrency = null,
            int? maxMemoryConcurrentLeases = null,
            int? interactiveBurstFairnessLimit = null,
            IReadOnlyDictionary<MemoryBudgetCategory, long>? extendedCategoryBudgets = null)
        {
            int processorCount = Math.Max(1, Environment.ProcessorCount);
            return new MemoryBudgetPolicy(
                mode: MemoryBudgetMode.AutomaticAdaptive,
                maxDecompressionMemoryBytes: maxDecompressionMemoryBytes ?? DefaultMaxDecompressionMemoryBytes,
                hasExplicitDecompressionBudget: maxDecompressionMemoryBytes.HasValue,
                maxReadBufferPoolBytes: maxReadBufferPoolBytes ?? DefaultMaxReadBufferPoolBytes,
                hasExplicitReadBufferPoolBudget: maxReadBufferPoolBytes.HasValue,
                maxPreviewMemoryBytes: maxPreviewMemoryBytes ?? DefaultMaxPreviewMemoryBytes,
                hasExplicitPreviewBudget: maxPreviewMemoryBytes.HasValue,
                maxExportMemoryBytes: maxExportMemoryBytes ?? DefaultMaxExportMemoryBytes,
                hasExplicitExportBudget: maxExportMemoryBytes.HasValue,
                maxTotalMemoryBytes: maxTotalMemoryBytes,
                maxPooledBufferBytes: maxPooledBufferBytes ?? DefaultMaxPooledBufferBytes,
                maxCpuConcurrency: maxCpuConcurrency ?? processorCount,
                maxIoConcurrency: maxIoConcurrency ?? processorCount,
                maxMemoryConcurrentLeases: maxMemoryConcurrentLeases ?? Math.Max(2, processorCount * 4),
                interactiveBurstFairnessLimit: interactiveBurstFairnessLimit ?? DefaultInteractiveBurstFairnessLimit,
                extendedCategoryBudgets: extendedCategoryBudgets);
        }

        public MemoryBudgetPolicy With(
            long? maxDecompressionMemoryBytes = null,
            long? maxReadBufferPoolBytes = null,
            long? maxPreviewMemoryBytes = null,
            long? maxExportMemoryBytes = null,
            long? maxTotalMemoryBytes = null,
            long? maxPooledBufferBytes = null,
            int? maxCpuConcurrency = null,
            int? maxIoConcurrency = null,
            int? maxMemoryConcurrentLeases = null,
            int? interactiveBurstFairnessLimit = null,
            MemoryBudgetMode? mode = null,
            IReadOnlyDictionary<MemoryBudgetCategory, long>? extendedCategoryBudgets = null)
        {
            return new MemoryBudgetPolicy(
                mode: mode ?? Mode,
                maxDecompressionMemoryBytes: maxDecompressionMemoryBytes ?? MaxDecompressionMemoryBytes,
                hasExplicitDecompressionBudget: maxDecompressionMemoryBytes.HasValue || _hasExplicitDecompressionBudget,
                maxReadBufferPoolBytes: maxReadBufferPoolBytes ?? MaxReadBufferPoolBytes,
                hasExplicitReadBufferPoolBudget: maxReadBufferPoolBytes.HasValue || _hasExplicitReadBufferPoolBudget,
                maxPreviewMemoryBytes: maxPreviewMemoryBytes ?? MaxPreviewMemoryBytes,
                hasExplicitPreviewBudget: maxPreviewMemoryBytes.HasValue || _hasExplicitPreviewBudget,
                maxExportMemoryBytes: maxExportMemoryBytes ?? MaxExportMemoryBytes,
                hasExplicitExportBudget: maxExportMemoryBytes.HasValue || _hasExplicitExportBudget,
                maxTotalMemoryBytes: maxTotalMemoryBytes ?? MaxTotalMemoryBytes,
                maxPooledBufferBytes: maxPooledBufferBytes ?? MaxPooledBufferBytes,
                maxCpuConcurrency: maxCpuConcurrency ?? MaxCpuConcurrency,
                maxIoConcurrency: maxIoConcurrency ?? MaxIoConcurrency,
                maxMemoryConcurrentLeases: maxMemoryConcurrentLeases ?? MaxMemoryConcurrentLeases,
                interactiveBurstFairnessLimit: interactiveBurstFairnessLimit ?? InteractiveBurstFairnessLimit,
                extendedCategoryBudgets: extendedCategoryBudgets ?? ExtendedCategoryBudgets);
        }

        private static IReadOnlyDictionary<MemoryBudgetCategory, long>? CopyAndValidateExtendedBudgets(
            IReadOnlyDictionary<MemoryBudgetCategory, long>? value)
        {
            if (value == null)
            {
                return null;
            }

            var copy = new Dictionary<MemoryBudgetCategory, long>(value.Count);
            foreach (var (category, budget) in value)
            {
                if ((int)category < 0 || (int)category >= MemoryBudgetCategories.DistinctCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(ExtendedCategoryBudgets), category, "Unknown memory budget category.");
                }

                copy[category] = ValidatePositive(budget, nameof(ExtendedCategoryBudgets));
            }

            return new ReadOnlyDictionary<MemoryBudgetCategory, long>(copy);
        }

        private static long ValidatePositive(long value, string paramName)
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be greater than zero.");
            }

            return value;
        }

        private static int ValidatePositive(int value, string paramName)
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be greater than zero.");
            }

            return value;
        }

        private static long SaturatingAdd(long a, long b)
        {
            if (a > long.MaxValue - b)
            {
                return long.MaxValue;
            }

            return a + b;
        }
    }

    public sealed record MemoryCategoryUsageSnapshot(
        MemoryBudgetCategory Category,
        long BudgetBytes,
        long CurrentReservedBytes,
        long PeakReservedBytes,
        int ActiveLeases,
        long TotalLeases,
        long BackpressureWaits,
        long DeniedLeases);

    public sealed record MemoryBudgetSnapshot(
        long CurrentReservedBytes,
        long PeakReservedBytes,
        long EffectiveMaxTotalMemoryBytes,
        int ActiveLeases,
        long TotalLeases,
        long BackpressureWaits,
        long InteractiveWaits,
        long BatchWaits,
        long DeniedLeases,
        long PooledBufferRentals,
        long PooledBufferReuses,
        long PooledBufferActiveBytes,
        long PooledBufferPeakBytes,
        long PooledBufferRetainedBytes,
        int MaxCpuConcurrency,
        int MaxIoConcurrency,
        int MaxMemoryConcurrentLeases,
        int ActiveCpuWork,
        int ActiveIoWork,
        IReadOnlyDictionary<MemoryBudgetCategory, MemoryCategoryUsageSnapshot> CategoryUsage);

    /// <summary>
    /// Idempotent handle representing reserved memory bytes under a <see cref="MemoryBudgetTracker"/>.
    /// </summary>
    public sealed class MemoryLease : IDisposable
    {
        private MemoryBudgetTracker? _owner;
        private long _reservedBytes;
        private int _disposed;

        internal MemoryLease(
            MemoryBudgetTracker owner,
            long reservedBytes,
            MemoryBudgetCategory category,
            WorkPriority priority)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _reservedBytes = reservedBytes;
            Category = category;
            Priority = priority;
        }

        internal MemoryBudgetTracker? Owner => Volatile.Read(ref _owner);
        public long ReservedBytes => Volatile.Read(ref _reservedBytes);
        public MemoryBudgetCategory Category { get; }
        public WorkPriority Priority { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal void SetReservedBytesLocked(long newBytes)
        {
            Volatile.Write(ref _reservedBytes, newBytes);
        }

        internal long TakeReservedBytesLocked()
        {
            return Interlocked.Exchange(ref _reservedBytes, 0);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseMemoryLease(this);
        }
    }

    /// <summary>
    /// Idempotent handle representing an acquired CPU or I/O concurrency slot.
    /// </summary>
    public sealed class ConcurrencyLease : IDisposable
    {
        private MemoryBudgetTracker? _owner;
        private int _disposed;

        internal ConcurrencyLease(MemoryBudgetTracker owner, ConcurrencyLane lane, WorkPriority priority)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            Lane = lane;
            Priority = priority;
        }

        public ConcurrencyLane Lane { get; }
        public WorkPriority Priority { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseConcurrencySlot(Lane);
        }
    }

    /// <summary>
    /// Double-return-safe pooled byte buffer paired with an optional <see cref="MemoryLease"/>.
    /// Eliminates redundant large array allocations and copies in read, decompression, and export hot paths.
    /// </summary>
    public sealed class PooledByteBuffer : IDisposable
    {
        private byte[]? _buffer;
        private MemoryBudgetTracker? _tracker;
        private MemoryLease? _lease;
        private readonly bool _returnToSharedArrayPool;
        private readonly bool _clearOnReturn;
        private int _disposed;

        internal PooledByteBuffer(
            byte[] buffer,
            int length,
            MemoryBudgetTracker? tracker,
            MemoryLease? lease,
            bool isPooled,
            bool wasReused,
            bool returnToSharedArrayPool,
            bool clearOnReturn)
        {
            _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
            Length = length;
            _tracker = tracker;
            _lease = lease;
            IsPooled = isPooled;
            WasReused = wasReused;
            _returnToSharedArrayPool = returnToSharedArrayPool;
            _clearOnReturn = clearOnReturn;
        }

        public int Length { get; }
        public bool IsPooled { get; }
        public bool WasReused { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public MemoryLease? Lease => Volatile.Read(ref _lease);

        public byte[] Array
        {
            get
            {
                var buffer = Volatile.Read(ref _buffer);
                if (buffer == null)
                {
                    throw new ObjectDisposedException(nameof(PooledByteBuffer));
                }

                return buffer;
            }
        }

        public int Capacity => Array.Length;
        public Span<byte> Span => Array.AsSpan(0, Length);
        public Memory<byte> Memory => Array.AsMemory(0, Length);
        public ArraySegment<byte> Segment => new(Array, 0, Length);

        public Span<byte> GetSlice(int offset, int count)
        {
            if ((uint)offset > (uint)Length || (uint)count > (uint)(Length - offset))
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            return Array.AsSpan(offset, count);
        }

        public byte[] CopyToExactArray()
        {
            var src = Array;
            if (Length == 0)
            {
                return System.Array.Empty<byte>();
            }

            var result = new byte[Length];
            Buffer.BlockCopy(src, 0, result, 0, Length);
            return result;
        }

        public static PooledByteBuffer Rent(
            int length,
            MemoryBudgetTracker? tracker = null,
            MemoryBudgetCategory category = MemoryBudgetCategory.ReadBufferPool,
            WorkPriority priority = WorkPriority.Batch,
            bool clearOnReturn = false,
            CancellationToken cancellationToken = default)
        {
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length), length, "Buffer length cannot be negative.");
            }

            if (tracker != null)
            {
                return tracker.RentBuffer(length, category, priority, clearOnReturn, cancellationToken);
            }

            if (length == 0)
            {
                return new PooledByteBuffer(
                    System.Array.Empty<byte>(),
                    0,
                    tracker: null,
                    lease: null,
                    isPooled: false,
                    wasReused: false,
                    returnToSharedArrayPool: false,
                    clearOnReturn: false);
            }

            var rented = length > 1024 * 1024 && length <= MemoryBudgetPolicy.DefaultMaxPooledBufferBytes
                ? BigArrayPool<byte>.Shared.Rent(length)
                : length <= MemoryBudgetPolicy.DefaultMaxPooledBufferBytes
                    ? ArrayPool<byte>.Shared.Rent(length)
                    : new byte[length];
            bool isPooled = length <= MemoryBudgetPolicy.DefaultMaxPooledBufferBytes;
            return new PooledByteBuffer(
                rented,
                length,
                tracker: null,
                lease: null,
                isPooled: isPooled,
                wasReused: false,
                returnToSharedArrayPool: isPooled,
                clearOnReturn: clearOnReturn);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var buffer = Interlocked.Exchange(ref _buffer, null);
            var tracker = Interlocked.Exchange(ref _tracker, null);
            var lease = Interlocked.Exchange(ref _lease, null);

            try
            {
                if (buffer != null && buffer.Length > 0)
                {
                    if (_clearOnReturn)
                    {
                        System.Array.Clear(buffer, 0, buffer.Length);
                    }

                    if (tracker != null)
                    {
                        tracker.ReturnPooledBuffer(buffer, IsPooled);
                    }
                    else if (_returnToSharedArrayPool)
                    {
                        if (Length > 1024 * 1024)
                        {
                            BigArrayPool<byte>.Shared.Return(buffer, clearArray: false);
                        }
                        else
                        {
                            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
                        }
                    }
                }
            }
            finally
            {
                lease?.Dispose();
            }
        }
    }

    /// <summary>
    /// Thread-safe runtime resource governor enforcing configurable memory budgets, backpressure,
    /// interactive-over-batch scheduling priority, bounded byte-buffer reuse, and independent CPU/I/O concurrency caps.
    /// </summary>
    public sealed class MemoryBudgetTracker : IDisposable
    {
        private const int MinBucketShift = 12; // 4 KiB
        private const int MaxBucketShift = 26; // 64 MiB
        private const int BucketCount = MaxBucketShift - MinBucketShift + 1;
        private const int CategoryCount = MemoryBudgetCategories.DistinctCount;

        private sealed class MemoryWaiter
        {
            public readonly long Bytes;
            public readonly MemoryBudgetCategory Category;
            public readonly WorkPriority Priority;
            public readonly ResourcePriority ResourcePriority;
            public readonly TaskCompletionSource<MemoryLease> Tcs;
            public LinkedListNode<MemoryWaiter>? Node;
            public CancellationTokenRegistration CancellationRegistration;
            public bool Completed;

            public MemoryWaiter(long bytes, MemoryBudgetCategory category, WorkPriority priority, ResourcePriority resourcePriority)
            {
                Bytes = bytes;
                Category = category;
                Priority = priority;
                ResourcePriority = resourcePriority;
                Tcs = new TaskCompletionSource<MemoryLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private sealed class ConcurrencyWaiter
        {
            public readonly ConcurrencyLane Lane;
            public readonly WorkPriority Priority;
            public readonly TaskCompletionSource<ConcurrencyLease> Tcs;
            public LinkedListNode<ConcurrencyWaiter>? Node;
            public CancellationTokenRegistration CancellationRegistration;
            public bool Completed;

            public ConcurrencyWaiter(ConcurrencyLane lane, WorkPriority priority)
            {
                Lane = lane;
                Priority = priority;
                Tcs = new TaskCompletionSource<ConcurrencyLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private sealed class LaneState
        {
            public readonly object Gate = new();
            public int Limit;
            public int Active;
            public int ConsecutiveInteractiveGrants;
            public readonly LinkedList<ConcurrencyWaiter> InteractiveWaiters = new();
            public readonly LinkedList<ConcurrencyWaiter> BatchWaiters = new();

            public LaneState(int limit)
            {
                Limit = limit;
            }
        }

        private readonly object _memoryGate = new();
        private readonly object _adaptiveUpdateGate = new();
        private readonly object _coordinatorHintGate = new();
        private readonly long[] _categoryCurrent = new long[CategoryCount];
        private readonly long[] _categoryPeak = new long[CategoryCount];
        private readonly int[] _categoryActiveLeases = new int[CategoryCount];
        private readonly long[] _categoryTotalLeases = new long[CategoryCount];
        private readonly long[] _categoryWaits = new long[CategoryCount];
        private readonly long[] _categoryDenied = new long[CategoryCount];

        private readonly LinkedList<MemoryWaiter> _interactiveMemoryWaiters = new();
        private readonly LinkedList<MemoryWaiter> _batchMemoryWaiters = new();
        private int _consecutiveInteractiveMemoryGrants;

        private readonly LaneState _cpuLane;
        private readonly LaneState _ioLane;

        private readonly object _poolGate = new();
        private readonly Stack<byte[]>[] _poolBuckets = new Stack<byte[]>[BucketCount];
        private long _pooledBufferRentals;
        private long _pooledBufferReuses;
        private long _pooledBufferActiveBytes;
        private long _pooledBufferPeakBytes;
        private long _pooledBufferRetainedBytes;

        private long _currentReservedBytes;
        private long _peakReservedBytes;
        private int _activeLeases;
        private long _totalLeases;
        private long _backpressureWaits;
        private long _interactiveWaits;
        private long _batchWaits;
        private long _deniedLeases;
        private long? _adaptiveMaxTotalBytes;
        private double _parallelismScale = 1.0;
        private bool _preferDiskSpill;
        private int _memoryInteractiveWaiterCount;
        private int _cpuInteractiveWaiterCount;
        private int _ioInteractiveWaiterCount;
        private int _reportedExternalInteractiveWaiters;
        private GlobalWorkloadCoordinator? _workloadCoordinator;
        private volatile bool _disposed;

        public MemoryBudgetTracker(MemoryBudgetPolicy? policy = null)
        {
            Policy = policy ?? MemoryBudgetPolicy.Default;
            _cpuLane = new LaneState(Policy.MaxCpuConcurrency);
            _ioLane = new LaneState(Policy.MaxIoConcurrency);
            for (int i = 0; i < BucketCount; i++)
            {
                _poolBuckets[i] = new Stack<byte[]>();
            }
        }

        public MemoryBudgetPolicy Policy { get; }

        public GlobalWorkloadCoordinator? WorkloadCoordinator => Volatile.Read(ref _workloadCoordinator);

        public void AttachWorkloadCoordinator(GlobalWorkloadCoordinator? coordinator)
        {
            GlobalWorkloadCoordinator? previous = null;
            bool wakePrevious = false;
            bool wakeCurrent = false;

            lock (_coordinatorHintGate)
            {
                previous = _workloadCoordinator;
                if (ReferenceEquals(previous, coordinator))
                {
                    return;
                }

                if (previous != null && _reportedExternalInteractiveWaiters > 0)
                {
                    wakePrevious = previous.ApplyExternalInteractiveWaitersDelta(-_reportedExternalInteractiveWaiters);
                }

                _reportedExternalInteractiveWaiters = 0;
                Volatile.Write(ref _workloadCoordinator, coordinator);

                if (coordinator != null)
                {
                    int desired = GetTotalInteractiveWaiterCount();
                    if (desired > 0)
                    {
                        wakeCurrent = coordinator.ApplyExternalInteractiveWaitersDelta(desired);
                        _reportedExternalInteractiveWaiters = desired;
                    }
                }
            }

            if (wakePrevious)
            {
                previous?.WakeGlobalWaitersIfPending();
            }

            if (wakeCurrent)
            {
                coordinator?.WakeGlobalWaitersIfPending();
            }
        }

        internal bool TryAttachWorkloadCoordinator(GlobalWorkloadCoordinator coordinator)
        {
            ArgumentNullException.ThrowIfNull(coordinator);
            bool wakeCurrent = false;

            lock (_coordinatorHintGate)
            {
                if (_workloadCoordinator != null)
                {
                    return false;
                }

                _reportedExternalInteractiveWaiters = 0;
                Volatile.Write(ref _workloadCoordinator, coordinator);

                int desired = GetTotalInteractiveWaiterCount();
                if (desired > 0)
                {
                    wakeCurrent = coordinator.ApplyExternalInteractiveWaitersDelta(desired);
                    _reportedExternalInteractiveWaiters = desired;
                }
            }

            if (wakeCurrent)
            {
                coordinator.WakeGlobalWaitersIfPending();
            }

            return true;
        }

        internal void DetachWorkloadCoordinatorIfMatches(GlobalWorkloadCoordinator? coordinator)
        {
            if (coordinator == null)
            {
                return;
            }

            bool wakePrevious = false;
            lock (_coordinatorHintGate)
            {
                if (!ReferenceEquals(_workloadCoordinator, coordinator))
                {
                    return;
                }

                if (_reportedExternalInteractiveWaiters > 0)
                {
                    wakePrevious = coordinator.ApplyExternalInteractiveWaitersDelta(-_reportedExternalInteractiveWaiters);
                }

                _reportedExternalInteractiveWaiters = 0;
                Volatile.Write(ref _workloadCoordinator, null);
            }

            if (wakePrevious)
            {
                coordinator.WakeGlobalWaitersIfPending();
            }
        }

        public long EffectiveMaxTotalMemoryBytes
        {
            get
            {
                lock (_memoryGate)
                {
                    return GetEffectiveTotalLimitLocked();
                }
            }
        }

        public int EffectiveMaxCpuConcurrency
        {
            get
            {
                lock (_cpuLane.Gate)
                {
                    return _cpuLane.Limit;
                }
            }
        }

        public int EffectiveMaxIoConcurrency
        {
            get
            {
                lock (_ioLane.Gate)
                {
                    return _ioLane.Limit;
                }
            }
        }

        public double ParallelismScale
        {
            get
            {
                lock (_memoryGate)
                {
                    return _parallelismScale;
                }
            }
        }

        public bool PreferDiskSpill
        {
            get
            {
                lock (_memoryGate)
                {
                    return _preferDiskSpill;
                }
            }
        }

        public long GetEffectiveCategoryCapBytes(MemoryBudgetCategory category)
        {
            if ((int)category < 0 || (int)category >= CategoryCount)
            {
                throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown memory budget category.");
            }

            lock (_memoryGate)
            {
                return GetEffectiveCategoryCapBytesLocked(category);
            }
        }

        public void UpdateAdaptiveLimits(
            long? adaptiveMaxTotalBytes,
            double parallelismScale = 1.0,
            bool preferDiskSpill = false)
        {
            if (adaptiveMaxTotalBytes.HasValue && adaptiveMaxTotalBytes.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(adaptiveMaxTotalBytes), adaptiveMaxTotalBytes.Value, "Adaptive total memory limit must be greater than zero.");
            }

            if (!double.IsFinite(parallelismScale) || parallelismScale <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(parallelismScale), parallelismScale, "Parallelism scale must be finite and greater than zero.");
            }

            double clampedScale = Math.Min(1.0, parallelismScale);
            List<(MemoryWaiter Waiter, MemoryLease Lease, CancellationTokenRegistration Registration)>? memoryGrants = null;
            List<(ConcurrencyWaiter Waiter, ConcurrencyLease Lease, CancellationTokenRegistration Registration)>? cpuGrants = null;
            List<(ConcurrencyWaiter Waiter, ConcurrencyLease Lease, CancellationTokenRegistration Registration)>? ioGrants = null;

            lock (_adaptiveUpdateGate)
            {
                lock (_memoryGate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _adaptiveMaxTotalBytes = adaptiveMaxTotalBytes;
                    _parallelismScale = clampedScale;
                    _preferDiskSpill = preferDiskSpill;
                    memoryGrants = DrainEligibleMemoryWaitersLocked();
                }

                lock (_cpuLane.Gate)
                {
                    if (!_disposed)
                    {
                        _cpuLane.Limit = ComputeScaledConcurrency(Policy.MaxCpuConcurrency, clampedScale);
                        cpuGrants = DrainEligibleConcurrencyWaitersLocked(ConcurrencyLane.Cpu, _cpuLane);
                    }
                }

                lock (_ioLane.Gate)
                {
                    if (!_disposed)
                    {
                        _ioLane.Limit = ComputeScaledConcurrency(Policy.MaxIoConcurrency, clampedScale);
                        ioGrants = DrainEligibleConcurrencyWaitersLocked(ConcurrencyLane.Io, _ioLane);
                    }
                }
            }

            if (memoryGrants != null)
            {
                CompleteMemoryGrants(memoryGrants);
            }

            if (cpuGrants != null)
            {
                CompleteConcurrencyGrants(cpuGrants);
            }

            if (ioGrants != null)
            {
                CompleteConcurrencyGrants(ioGrants);
            }

            NotifyInteractiveWaitersHint();
        }

        public long TrimReadBufferPool(long targetRetainedBytes = 0)
        {
            if (targetRetainedBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetRetainedBytes), targetRetainedBytes, "Target retained bytes cannot be negative.");
            }

            long reclaimed = 0;
            lock (_poolGate)
            {
                for (int i = BucketCount - 1; i >= 0 && _pooledBufferRetainedBytes > targetRetainedBytes; i--)
                {
                    var stack = _poolBuckets[i];
                    while (stack.Count > 0 && _pooledBufferRetainedBytes > targetRetainedBytes)
                    {
                        var buffer = stack.Pop();
                        _pooledBufferRetainedBytes = Math.Max(0L, _pooledBufferRetainedBytes - buffer.Length);
                        reclaimed += buffer.Length;
                    }
                }
            }

            return reclaimed;
        }

        public bool TryResizeLease(MemoryLease lease, long newBytes)
        {
            ArgumentNullException.ThrowIfNull(lease);
            if (newBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(newBytes), newBytes, "Resized lease bytes cannot be negative.");
            }

            var owner = lease.Owner;
            if (lease.IsDisposed)
            {
                return false;
            }

            if (!ReferenceEquals(owner, this))
            {
                throw new InvalidOperationException("MemoryLease does not belong to this MemoryBudgetTracker.");
            }

            List<(MemoryWaiter Waiter, MemoryLease Lease, CancellationTokenRegistration Registration)>? grants = null;
            bool resized = false;

            lock (_memoryGate)
            {
                if (_disposed || lease.IsDisposed)
                {
                    return false;
                }

                long oldBytes = lease.ReservedBytes;
                if (newBytes == oldBytes)
                {
                    return true;
                }

                int catIdx = (int)lease.Category;
                if (newBytes < oldBytes)
                {
                    long release = oldBytes - newBytes;
                    lease.SetReservedBytesLocked(newBytes);
                    _currentReservedBytes = Math.Max(0L, _currentReservedBytes - release);
                    _categoryCurrent[catIdx] = Math.Max(0L, _categoryCurrent[catIdx] - release);
                    grants = DrainEligibleMemoryWaitersLocked();
                    resized = true;
                }
                else
                {
                    long delta = newBytes - oldBytes;
                    long totalLimit = GetEffectiveTotalLimitLocked();
                    long catLimit = GetCategoryBudgetBytesLocked(lease.Category, totalLimit);
                    if (delta <= totalLimit - _currentReservedBytes && delta <= catLimit - _categoryCurrent[catIdx])
                    {
                        lease.SetReservedBytesLocked(newBytes);
                        _currentReservedBytes += delta;
                        if (_currentReservedBytes > _peakReservedBytes)
                        {
                            _peakReservedBytes = _currentReservedBytes;
                        }

                        _categoryCurrent[catIdx] += delta;
                        if (_categoryCurrent[catIdx] > _categoryPeak[catIdx])
                        {
                            _categoryPeak[catIdx] = _categoryCurrent[catIdx];
                        }

                        resized = true;
                    }
                }
            }

            if (grants != null)
            {
                CompleteMemoryGrants(grants);
                NotifyInteractiveWaitersHint();
            }

            return resized;
        }

        public bool TryAcquire(
            long bytes,
            MemoryBudgetCategory category,
            ResourcePriority priority,
            out MemoryLease? lease)
        {
            return TryAcquire(bytes, category, out lease, priority.ToWorkPriority());
        }

        public bool TryAcquire(
            long bytes,
            MemoryBudgetCategory category,
            out MemoryLease? lease,
            WorkPriority priority = WorkPriority.Batch)
        {
            ValidateBytesAndCategory(bytes, category);
            lease = null;

            lock (_memoryGate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                }

                if (CanGrantMemoryLocked(bytes, category, priority, isQueuedWaiter: false))
                {
                    lease = CommitMemoryGrantLocked(bytes, category, priority);
                    return true;
                }

                _deniedLeases++;
                _categoryDenied[(int)category]++;
                return false;
            }
        }

        public ValueTask<MemoryLease> AcquireAsync(
            long bytes,
            MemoryBudgetCategory category,
            CancellationToken cancellationToken)
        {
            return AcquireAsyncCore(bytes, category, WorkPriority.Batch, ResourcePriorityExtensions.FromWorkPriority(WorkPriority.Batch), cancellationToken);
        }

        public ValueTask<MemoryLease> AcquireAsync(
            long bytes,
            MemoryBudgetCategory category,
            ResourcePriority priority,
            CancellationToken cancellationToken = default)
        {
            return AcquireAsyncCore(bytes, category, priority.ToWorkPriority(), priority, cancellationToken);
        }

        public ValueTask<MemoryLease> AcquireAsync(
            long bytes,
            MemoryBudgetCategory category,
            WorkPriority priority = WorkPriority.Batch,
            CancellationToken cancellationToken = default)
        {
            return AcquireAsyncCore(bytes, category, priority, ResourcePriorityExtensions.FromWorkPriority(priority), cancellationToken);
        }

        private ValueTask<MemoryLease> AcquireAsyncCore(
            long bytes,
            MemoryBudgetCategory category,
            WorkPriority priority,
            ResourcePriority resourcePriority,
            CancellationToken cancellationToken)
        {
            ValidateBytesAndCategory(bytes, category);
            cancellationToken.ThrowIfCancellationRequested();

            MemoryWaiter waiter;
            long effectiveCapExceeded = 0;
            bool notifyInteractive = false;
            lock (_memoryGate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                }

                long effectiveCap = GetEffectiveCategoryCapBytesLocked(category);
                if (bytes > effectiveCap)
                {
                    _deniedLeases++;
                    _categoryDenied[(int)category]++;
                    effectiveCapExceeded = effectiveCap;
                }
                else
                {
                    if (CanGrantMemoryLocked(bytes, category, priority, isQueuedWaiter: false))
                    {
                        return ValueTask.FromResult(CommitMemoryGrantLocked(bytes, category, priority));
                    }

                    waiter = new MemoryWaiter(bytes, category, priority, resourcePriority);
                    var queue = priority == WorkPriority.Interactive
                        ? _interactiveMemoryWaiters
                        : _batchMemoryWaiters;
                    InsertMemoryWaiterByPriority(queue, waiter);

                    _backpressureWaits++;
                    _categoryWaits[(int)category]++;
                    if (priority == WorkPriority.Interactive)
                    {
                        _interactiveWaits++;
                        Volatile.Write(ref _memoryInteractiveWaiterCount, _interactiveMemoryWaiters.Count);
                        notifyInteractive = true;
                    }
                    else
                    {
                        _batchWaits++;
                    }

                    goto RegisterCancellation;
                }
            }

            throw new InvalidOperationException(
                $"Requested memory lease of {bytes} bytes exceeds configured {category} budget of {effectiveCapExceeded} bytes.");

        RegisterCancellation:
            if (notifyInteractive)
            {
                NotifyInteractiveWaitersHint();
            }

            if (cancellationToken.CanBeCanceled)
            {
                var reg = cancellationToken.Register(static state =>
                {
                    var (tracker, targetWaiter, token) = ((MemoryBudgetTracker, MemoryWaiter, CancellationToken))state!;
                    tracker.CancelMemoryWaiter(targetWaiter, token);
                }, (this, waiter, cancellationToken));

                bool shouldDisposeNow;
                lock (_memoryGate)
                {
                    if (waiter.Completed)
                    {
                        shouldDisposeNow = true;
                    }
                    else
                    {
                        waiter.CancellationRegistration = reg;
                        shouldDisposeNow = false;
                    }
                }

                if (shouldDisposeNow)
                {
                    reg.Dispose();
                }
            }

            return new ValueTask<MemoryLease>(waiter.Tcs.Task);
        }

        public MemoryLease Acquire(
            long bytes,
            MemoryBudgetCategory category,
            WorkPriority priority = WorkPriority.Batch,
            CancellationToken cancellationToken = default)
        {
            var vt = AcquireAsync(bytes, category, priority, cancellationToken);
            return vt.IsCompletedSuccessfully ? vt.Result : vt.AsTask().GetAwaiter().GetResult();
        }

        public bool TryAcquireCpuSlot(out ConcurrencyLease? lease, WorkPriority priority = WorkPriority.Batch) =>
            TryAcquireLaneSlot(ConcurrencyLane.Cpu, priority, out lease);

        public ValueTask<ConcurrencyLease> AcquireCpuSlotAsync(
            WorkPriority priority = WorkPriority.Batch,
            CancellationToken cancellationToken = default) =>
            AcquireLaneSlotAsync(ConcurrencyLane.Cpu, priority, cancellationToken);

        public bool TryAcquireIoSlot(out ConcurrencyLease? lease, WorkPriority priority = WorkPriority.Batch) =>
            TryAcquireLaneSlot(ConcurrencyLane.Io, priority, out lease);

        public ValueTask<ConcurrencyLease> AcquireIoSlotAsync(
            WorkPriority priority = WorkPriority.Batch,
            CancellationToken cancellationToken = default) =>
            AcquireLaneSlotAsync(ConcurrencyLane.Io, priority, cancellationToken);

        public bool TryRentBuffer(
            int minimumLength,
            out PooledByteBuffer? buffer,
            MemoryBudgetCategory category = MemoryBudgetCategory.ReadBufferPool,
            WorkPriority priority = WorkPriority.Batch,
            bool clearOnReturn = false)
        {
            if (minimumLength < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(minimumLength), minimumLength, "Buffer length cannot be negative.");
            }

            if (minimumLength == 0)
            {
                buffer = new PooledByteBuffer(
                    Array.Empty<byte>(),
                    0,
                    tracker: null,
                    lease: null,
                    isPooled: false,
                    wasReused: false,
                    returnToSharedArrayPool: false,
                    clearOnReturn: false);
                return true;
            }

            if ((int)category < 0 || (int)category >= CategoryCount)
            {
                throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown memory budget category.");
            }

            bool hasBucket = TryGetBucketIndex(minimumLength, out int bucketIndex, out int bucketSize)
                && bucketSize <= Policy.MaxPooledBufferBytes;
            bool eligibleForPool = false;
            MemoryLease? lease = null;

            lock (_memoryGate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                }

                long effectiveCap = GetEffectiveCategoryCapBytesLocked(category);
                eligibleForPool = hasBucket && bucketSize <= effectiveCap;
                int allocationSize = eligibleForPool ? bucketSize : minimumLength;

                if (CanGrantMemoryLocked(allocationSize, category, priority, isQueuedWaiter: false))
                {
                    lease = CommitMemoryGrantLocked(allocationSize, category, priority);
                }
                else
                {
                    _deniedLeases++;
                    _categoryDenied[(int)category]++;
                }
            }

            if (lease == null)
            {
                buffer = null;
                return false;
            }

            buffer = AllocateOrPopPooledBuffer(minimumLength, eligibleForPool, bucketIndex, bucketSize, lease, clearOnReturn);
            return true;
        }

        public PooledByteBuffer RentBuffer(
            int minimumLength,
            MemoryBudgetCategory category = MemoryBudgetCategory.ReadBufferPool,
            WorkPriority priority = WorkPriority.Batch,
            bool clearOnReturn = false,
            CancellationToken cancellationToken = default)
        {
            var vt = RentBufferAsync(minimumLength, category, priority, clearOnReturn, cancellationToken);
            return vt.IsCompletedSuccessfully ? vt.Result : vt.AsTask().GetAwaiter().GetResult();
        }

        public async ValueTask<PooledByteBuffer> RentBufferAsync(
            int minimumLength,
            MemoryBudgetCategory category = MemoryBudgetCategory.ReadBufferPool,
            WorkPriority priority = WorkPriority.Batch,
            bool clearOnReturn = false,
            CancellationToken cancellationToken = default)
        {
            if (minimumLength < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(minimumLength), minimumLength, "Buffer length cannot be negative.");
            }

            if (minimumLength == 0)
            {
                return new PooledByteBuffer(
                    Array.Empty<byte>(),
                    0,
                    tracker: null,
                    lease: null,
                    isPooled: false,
                    wasReused: false,
                    returnToSharedArrayPool: false,
                    clearOnReturn: false);
            }

            if ((int)category < 0 || (int)category >= CategoryCount)
            {
                throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown memory budget category.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            bool hasBucket = TryGetBucketIndex(minimumLength, out int bucketIndex, out int bucketSize)
                && bucketSize <= Policy.MaxPooledBufferBytes;
            bool eligibleForPool;
            MemoryLease? immediateLease = null;
            MemoryWaiter? waiter = null;
            long effectiveCapExceeded = 0;
            bool notifyInteractive = false;

            lock (_memoryGate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                }

                long effectiveCap = GetEffectiveCategoryCapBytesLocked(category);
                eligibleForPool = hasBucket && bucketSize <= effectiveCap;
                int allocationSize = eligibleForPool ? bucketSize : minimumLength;

                if (allocationSize > effectiveCap)
                {
                    _deniedLeases++;
                    _categoryDenied[(int)category]++;
                    effectiveCapExceeded = effectiveCap;
                }
                else if (CanGrantMemoryLocked(allocationSize, category, priority, isQueuedWaiter: false))
                {
                    immediateLease = CommitMemoryGrantLocked(allocationSize, category, priority);
                }
                else
                {
                    waiter = new MemoryWaiter(
                        allocationSize,
                        category,
                        priority,
                        ResourcePriorityExtensions.FromWorkPriority(priority));
                    var queue = priority == WorkPriority.Interactive
                        ? _interactiveMemoryWaiters
                        : _batchMemoryWaiters;
                    InsertMemoryWaiterByPriority(queue, waiter);

                    _backpressureWaits++;
                    _categoryWaits[(int)category]++;
                    if (priority == WorkPriority.Interactive)
                    {
                        _interactiveWaits++;
                        Volatile.Write(ref _memoryInteractiveWaiterCount, _interactiveMemoryWaiters.Count);
                        notifyInteractive = true;
                    }
                    else
                    {
                        _batchWaits++;
                    }
                }
            }

            if (effectiveCapExceeded > 0)
            {
                throw new InvalidOperationException(
                    $"Requested memory lease of {minimumLength} bytes exceeds configured {category} budget of {effectiveCapExceeded} bytes.");
            }

            if (notifyInteractive)
            {
                NotifyInteractiveWaitersHint();
            }

            MemoryLease lease;
            if (immediateLease != null)
            {
                lease = immediateLease;
            }
            else
            {
                if (cancellationToken.CanBeCanceled)
                {
                    var reg = cancellationToken.Register(static state =>
                    {
                        var (tracker, targetWaiter, token) = ((MemoryBudgetTracker, MemoryWaiter, CancellationToken))state!;
                        tracker.CancelMemoryWaiter(targetWaiter, token);
                    }, (this, waiter!, cancellationToken));

                    bool shouldDisposeNow;
                    lock (_memoryGate)
                    {
                        if (waiter!.Completed)
                        {
                            shouldDisposeNow = true;
                        }
                        else
                        {
                            waiter.CancellationRegistration = reg;
                            shouldDisposeNow = false;
                        }
                    }

                    if (shouldDisposeNow)
                    {
                        reg.Dispose();
                    }
                }

                lease = await waiter!.Tcs.Task.ConfigureAwait(false);
            }

            return AllocateOrPopPooledBuffer(minimumLength, eligibleForPool, bucketIndex, bucketSize, lease, clearOnReturn);
        }

        private PooledByteBuffer AllocateOrPopPooledBuffer(
            int minimumLength,
            bool eligibleForPool,
            int bucketIndex,
            int bucketSize,
            MemoryLease lease,
            bool clearOnReturn)
        {
            try
            {
                byte[] buffer;
                bool wasReused = false;

                if (eligibleForPool)
                {
                    lock (_poolGate)
                    {
                        if (_disposed)
                        {
                            throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                        }

                        var stack = _poolBuckets[bucketIndex];
                        if (stack.Count > 0)
                        {
                            buffer = stack.Pop();
                            _pooledBufferRetainedBytes -= buffer.Length;
                            _pooledBufferReuses++;
                            wasReused = true;
                        }
                        else
                        {
                            buffer = GC.AllocateUninitializedArray<byte>(bucketSize);
                        }

                        _pooledBufferRentals++;
                        _pooledBufferActiveBytes += buffer.Length;
                        if (_pooledBufferActiveBytes > _pooledBufferPeakBytes)
                        {
                            _pooledBufferPeakBytes = _pooledBufferActiveBytes;
                        }
                    }
                }
                else
                {
                    buffer = GC.AllocateUninitializedArray<byte>(minimumLength);
                    lock (_poolGate)
                    {
                        if (_disposed)
                        {
                            throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                        }

                        _pooledBufferRentals++;
                        _pooledBufferActiveBytes += buffer.Length;
                        if (_pooledBufferActiveBytes > _pooledBufferPeakBytes)
                        {
                            _pooledBufferPeakBytes = _pooledBufferActiveBytes;
                        }
                    }
                }

                return new PooledByteBuffer(
                    buffer,
                    minimumLength,
                    tracker: this,
                    lease: lease,
                    isPooled: eligibleForPool,
                    wasReused: wasReused,
                    returnToSharedArrayPool: false,
                    clearOnReturn: clearOnReturn);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        internal void ReturnPooledBuffer(byte[] buffer, bool eligibleForPool)
        {
            if (buffer == null || buffer.Length == 0)
            {
                return;
            }

            long maxRetainedBytes = Policy.Mode == MemoryBudgetMode.AutomaticAdaptive
                ? GetEffectiveCategoryCapBytes(MemoryBudgetCategory.ReadBufferPool)
                : Policy.MaxReadBufferPoolBytes;

            lock (_poolGate)
            {
                _pooledBufferActiveBytes = Math.Max(0L, _pooledBufferActiveBytes - buffer.Length);

                if (_disposed || !eligibleForPool)
                {
                    return;
                }

                if (buffer.Length <= Policy.MaxPooledBufferBytes
                    && TryGetExactBucketIndex(buffer.Length, out int bucketIndex)
                    && _pooledBufferRetainedBytes + buffer.Length <= maxRetainedBytes)
                {
                    _poolBuckets[bucketIndex].Push(buffer);
                    _pooledBufferRetainedBytes += buffer.Length;
                }
            }
        }

        public MemoryBudgetSnapshot GetSnapshot()
        {
            long pooledRentals;
            long pooledReuses;
            long pooledActive;
            long pooledPeak;
            long pooledRetained;

            lock (_poolGate)
            {
                pooledRentals = _pooledBufferRentals;
                pooledReuses = _pooledBufferReuses;
                pooledActive = _pooledBufferActiveBytes;
                pooledPeak = _pooledBufferPeakBytes;
                pooledRetained = _pooledBufferRetainedBytes;
            }

            int maxCpu;
            int activeCpu;
            lock (_cpuLane.Gate)
            {
                maxCpu = _cpuLane.Limit;
                activeCpu = _cpuLane.Active;
            }

            int maxIo;
            int activeIo;
            lock (_ioLane.Gate)
            {
                maxIo = _ioLane.Limit;
                activeIo = _ioLane.Active;
            }

            lock (_memoryGate)
            {
                long effectiveTotalLimit = GetEffectiveTotalLimitLocked();
                var categories = new Dictionary<MemoryBudgetCategory, MemoryCategoryUsageSnapshot>(CategoryCount);
                for (int i = 0; i < CategoryCount; i++)
                {
                    var cat = (MemoryBudgetCategory)i;
                    categories[cat] = new MemoryCategoryUsageSnapshot(
                        cat,
                        GetCategoryBudgetBytesLocked(cat, effectiveTotalLimit),
                        _categoryCurrent[i],
                        _categoryPeak[i],
                        _categoryActiveLeases[i],
                        _categoryTotalLeases[i],
                        _categoryWaits[i],
                        _categoryDenied[i]);
                }

                return new MemoryBudgetSnapshot(
                    CurrentReservedBytes: _currentReservedBytes,
                    PeakReservedBytes: _peakReservedBytes,
                    EffectiveMaxTotalMemoryBytes: effectiveTotalLimit,
                    ActiveLeases: _activeLeases,
                    TotalLeases: _totalLeases,
                    BackpressureWaits: _backpressureWaits,
                    InteractiveWaits: _interactiveWaits,
                    BatchWaits: _batchWaits,
                    DeniedLeases: _deniedLeases,
                    PooledBufferRentals: pooledRentals,
                    PooledBufferReuses: pooledReuses,
                    PooledBufferActiveBytes: pooledActive,
                    PooledBufferPeakBytes: pooledPeak,
                    PooledBufferRetainedBytes: pooledRetained,
                    MaxCpuConcurrency: maxCpu,
                    MaxIoConcurrency: maxIo,
                    MaxMemoryConcurrentLeases: Policy.MaxMemoryConcurrentLeases,
                    ActiveCpuWork: activeCpu,
                    ActiveIoWork: activeIo,
                    CategoryUsage: categories);
            }
        }

        internal void ReleaseMemoryLease(MemoryLease lease)
        {
            List<(MemoryWaiter Waiter, MemoryLease Lease, CancellationTokenRegistration Registration)>? grants = null;

            lock (_memoryGate)
            {
                long bytes = lease.TakeReservedBytesLocked();
                int catIdx = (int)lease.Category;
                _currentReservedBytes = Math.Max(0L, _currentReservedBytes - bytes);
                _categoryCurrent[catIdx] = Math.Max(0L, _categoryCurrent[catIdx] - bytes);
                _activeLeases = Math.Max(0, _activeLeases - 1);
                _categoryActiveLeases[catIdx] = Math.Max(0, _categoryActiveLeases[catIdx] - 1);

                if (!_disposed)
                {
                    grants = DrainEligibleMemoryWaitersLocked();
                }
            }

            if (grants != null)
            {
                CompleteMemoryGrants(grants);
                NotifyInteractiveWaitersHint();
            }
        }

        internal void ReleaseConcurrencySlot(ConcurrencyLane lane)
        {
            List<(ConcurrencyWaiter Waiter, ConcurrencyLease Lease, CancellationTokenRegistration Registration)>? grants = null;
            var laneState = GetLaneState(lane);

            lock (laneState.Gate)
            {
                laneState.Active = Math.Max(0, laneState.Active - 1);

                if (!_disposed)
                {
                    grants = DrainEligibleConcurrencyWaitersLocked(lane, laneState);
                }
            }

            if (grants != null)
            {
                CompleteConcurrencyGrants(grants);
                NotifyInteractiveWaitersHint();
            }
        }

        private bool TryAcquireLaneSlot(ConcurrencyLane lane, WorkPriority priority, out ConcurrencyLease? lease)
        {
            lease = null;
            var laneState = GetLaneState(lane);
            lock (laneState.Gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                }

                bool blockedByInteractive = priority == WorkPriority.Batch && laneState.InteractiveWaiters.Count > 0;
                if (!blockedByInteractive && laneState.Active < laneState.Limit)
                {
                    laneState.Active++;
                    lease = new ConcurrencyLease(this, lane, priority);
                    return true;
                }

                return false;
            }
        }

        private ValueTask<ConcurrencyLease> AcquireLaneSlotAsync(
            ConcurrencyLane lane,
            WorkPriority priority,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ConcurrencyWaiter waiter;
            var laneState = GetLaneState(lane);
            bool notifyInteractive = false;
            lock (laneState.Gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(MemoryBudgetTracker));
                }

                bool blockedByInteractive = priority == WorkPriority.Batch && laneState.InteractiveWaiters.Count > 0;
                if (!blockedByInteractive && laneState.Active < laneState.Limit)
                {
                    laneState.Active++;
                    return ValueTask.FromResult(new ConcurrencyLease(this, lane, priority));
                }

                waiter = new ConcurrencyWaiter(lane, priority);
                var queue = priority == WorkPriority.Interactive
                    ? laneState.InteractiveWaiters
                    : laneState.BatchWaiters;
                waiter.Node = queue.AddLast(waiter);
                if (priority == WorkPriority.Interactive)
                {
                    SetLaneInteractiveWaiterCount(lane, laneState.InteractiveWaiters.Count);
                    notifyInteractive = true;
                }
            }

            if (notifyInteractive)
            {
                NotifyInteractiveWaitersHint();
            }

            if (cancellationToken.CanBeCanceled)
            {
                var reg = cancellationToken.Register(static state =>
                {
                    var (tracker, targetWaiter, token) = ((MemoryBudgetTracker, ConcurrencyWaiter, CancellationToken))state!;
                    tracker.CancelConcurrencyWaiter(targetWaiter, token);
                }, (this, waiter, cancellationToken));

                bool shouldDisposeNow;
                lock (laneState.Gate)
                {
                    if (waiter.Completed)
                    {
                        shouldDisposeNow = true;
                    }
                    else
                    {
                        waiter.CancellationRegistration = reg;
                        shouldDisposeNow = false;
                    }
                }

                if (shouldDisposeNow)
                {
                    reg.Dispose();
                }
            }

            return new ValueTask<ConcurrencyLease>(waiter.Tcs.Task);
        }

        private LaneState GetLaneState(ConcurrencyLane lane) => lane switch
        {
            ConcurrencyLane.Cpu => _cpuLane,
            ConcurrencyLane.Io => _ioLane,
            _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, "Unknown concurrency lane.")
        };

        private long GetEffectiveTotalLimitLocked()
        {
            long policyTotal = Policy.EffectiveMaxTotalMemoryBytes;
            if (!_adaptiveMaxTotalBytes.HasValue)
            {
                return policyTotal;
            }

            if (Policy.Mode == MemoryBudgetMode.AutomaticAdaptive && !Policy.MaxTotalMemoryBytes.HasValue)
            {
                return _adaptiveMaxTotalBytes.Value;
            }

            return Math.Min(policyTotal, _adaptiveMaxTotalBytes.Value);
        }

        private long GetCategoryBudgetBytesLocked(MemoryBudgetCategory category, long effectiveTotalLimit)
        {
            if (Policy.HasExplicitCategoryBudget(category))
            {
                return Policy.GetCategoryBudgetBytes(category);
            }

            if (Policy.Mode == MemoryBudgetMode.AutomaticAdaptive || category == MemoryBudgetCategory.Thumbnails)
            {
                double fraction = MemoryBudgetCategories.GetDefaultAdaptiveFraction(category);
                return Math.Max(1L, (long)Math.Floor(effectiveTotalLimit * fraction));
            }

            return effectiveTotalLimit;
        }

        private long GetEffectiveCategoryCapBytesLocked(MemoryBudgetCategory category)
        {
            long totalLimit = GetEffectiveTotalLimitLocked();
            return Math.Min(GetCategoryBudgetBytesLocked(category, totalLimit), totalLimit);
        }

        private static int ComputeScaledConcurrency(int baseLimit, double scale)
        {
            if (scale >= 1.0)
            {
                return baseLimit;
            }

            return Math.Clamp((int)Math.Floor(baseLimit * scale), 1, baseLimit);
        }

        private static void InsertMemoryWaiterByPriority(LinkedList<MemoryWaiter> queue, MemoryWaiter waiter)
        {
            var node = queue.Last;
            while (node != null && node.Value.ResourcePriority < waiter.ResourcePriority)
            {
                node = node.Previous;
            }

            waiter.Node = node == null
                ? queue.AddFirst(waiter)
                : queue.AddAfter(node, waiter);
        }

        private bool CanGrantMemoryLocked(long bytes, MemoryBudgetCategory category, WorkPriority priority, bool isQueuedWaiter)
        {
            if (_activeLeases >= Policy.MaxMemoryConcurrentLeases)
            {
                return false;
            }

            // Do not allow an incoming non-queued batch request to jump ahead of waiting interactive work.
            if (!isQueuedWaiter && priority == WorkPriority.Batch && _interactiveMemoryWaiters.Count > 0)
            {
                return false;
            }

            long totalLimit = GetEffectiveTotalLimitLocked();
            if (bytes > totalLimit - _currentReservedBytes)
            {
                return false;
            }

            int catIdx = (int)category;
            long catLimit = GetCategoryBudgetBytesLocked(category, totalLimit);
            if (bytes > catLimit - _categoryCurrent[catIdx])
            {
                return false;
            }

            return true;
        }

        private MemoryLease CommitMemoryGrantLocked(long bytes, MemoryBudgetCategory category, WorkPriority priority)
        {
            int catIdx = (int)category;
            _currentReservedBytes += bytes;
            if (_currentReservedBytes > _peakReservedBytes)
            {
                _peakReservedBytes = _currentReservedBytes;
            }

            _categoryCurrent[catIdx] += bytes;
            if (_categoryCurrent[catIdx] > _categoryPeak[catIdx])
            {
                _categoryPeak[catIdx] = _categoryCurrent[catIdx];
            }

            _activeLeases++;
            _totalLeases++;
            _categoryActiveLeases[catIdx]++;
            _categoryTotalLeases[catIdx]++;

            return new MemoryLease(this, bytes, category, priority);
        }

        private List<(MemoryWaiter Waiter, MemoryLease Lease, CancellationTokenRegistration Registration)>? DrainEligibleMemoryWaitersLocked()
        {
            List<(MemoryWaiter Waiter, MemoryLease Lease, CancellationTokenRegistration Registration)>? grants = null;

            while (_activeLeases < Policy.MaxMemoryConcurrentLeases)
            {
                bool hasInteractive = _interactiveMemoryWaiters.Count > 0;
                bool hasBatch = _batchMemoryWaiters.Count > 0;
                if (!hasInteractive && !hasBatch)
                {
                    break;
                }

                bool preferBatchForFairness = hasInteractive
                    && hasBatch
                    && _consecutiveInteractiveMemoryGrants >= Policy.InteractiveBurstFairnessLimit;

                MemoryWaiter? selected = null;
                if (preferBatchForFairness)
                {
                    selected = TryDequeueEligibleMemoryWaiterLocked(_batchMemoryWaiters);
                    if (selected != null)
                    {
                        _consecutiveInteractiveMemoryGrants = 0;
                    }
                    else
                    {
                        selected = TryDequeueEligibleMemoryWaiterLocked(_interactiveMemoryWaiters);
                        if (selected != null)
                        {
                            _consecutiveInteractiveMemoryGrants++;
                        }
                    }
                }
                else
                {
                    selected = TryDequeueEligibleMemoryWaiterLocked(_interactiveMemoryWaiters);
                    if (selected != null)
                    {
                        _consecutiveInteractiveMemoryGrants = hasBatch ? _consecutiveInteractiveMemoryGrants + 1 : 0;
                    }
                    else
                    {
                        selected = TryDequeueEligibleMemoryWaiterLocked(_batchMemoryWaiters);
                        if (selected != null)
                        {
                            _consecutiveInteractiveMemoryGrants = 0;
                        }
                    }
                }

                if (selected == null)
                {
                    break;
                }

                selected.Completed = true;
                var reg = selected.CancellationRegistration;
                selected.CancellationRegistration = default;
                var lease = CommitMemoryGrantLocked(selected.Bytes, selected.Category, selected.Priority);
                grants ??= new List<(MemoryWaiter, MemoryLease, CancellationTokenRegistration)>();
                grants.Add((selected, lease, reg));
            }

            Volatile.Write(ref _memoryInteractiveWaiterCount, _interactiveMemoryWaiters.Count);
            return grants;
        }

        private MemoryWaiter? TryDequeueEligibleMemoryWaiterLocked(LinkedList<MemoryWaiter> queue)
        {
            var node = queue.First;
            while (node != null)
            {
                var next = node.Next;
                var candidate = node.Value;
                if (candidate.Completed)
                {
                    queue.Remove(node);
                    candidate.Node = null;
                    node = next;
                    continue;
                }

                if (CanGrantMemoryLocked(candidate.Bytes, candidate.Category, candidate.Priority, isQueuedWaiter: true))
                {
                    queue.Remove(node);
                    candidate.Node = null;
                    return candidate;
                }

                node = next;
            }

            return null;
        }

        private List<(ConcurrencyWaiter Waiter, ConcurrencyLease Lease, CancellationTokenRegistration Registration)>? DrainEligibleConcurrencyWaitersLocked(
            ConcurrencyLane lane,
            LaneState laneState)
        {
            List<(ConcurrencyWaiter Waiter, ConcurrencyLease Lease, CancellationTokenRegistration Registration)>? grants = null;

            while (laneState.Active < laneState.Limit)
            {
                bool hasInteractive = laneState.InteractiveWaiters.Count > 0;
                bool hasBatch = laneState.BatchWaiters.Count > 0;
                if (!hasInteractive && !hasBatch)
                {
                    break;
                }

                bool preferBatchForFairness = hasInteractive
                    && hasBatch
                    && laneState.ConsecutiveInteractiveGrants >= Policy.InteractiveBurstFairnessLimit;

                ConcurrencyWaiter? selected = null;
                if (preferBatchForFairness)
                {
                    selected = DequeueFirstLiveConcurrencyWaiterLocked(laneState.BatchWaiters);
                    if (selected != null)
                    {
                        laneState.ConsecutiveInteractiveGrants = 0;
                    }
                    else
                    {
                        selected = DequeueFirstLiveConcurrencyWaiterLocked(laneState.InteractiveWaiters);
                        if (selected != null)
                        {
                            laneState.ConsecutiveInteractiveGrants++;
                        }
                    }
                }
                else
                {
                    selected = DequeueFirstLiveConcurrencyWaiterLocked(laneState.InteractiveWaiters);
                    if (selected != null)
                    {
                        laneState.ConsecutiveInteractiveGrants = hasBatch ? laneState.ConsecutiveInteractiveGrants + 1 : 0;
                    }
                    else
                    {
                        selected = DequeueFirstLiveConcurrencyWaiterLocked(laneState.BatchWaiters);
                        if (selected != null)
                        {
                            laneState.ConsecutiveInteractiveGrants = 0;
                        }
                    }
                }

                if (selected == null)
                {
                    break;
                }

                selected.Completed = true;
                var reg = selected.CancellationRegistration;
                selected.CancellationRegistration = default;
                laneState.Active++;
                var lease = new ConcurrencyLease(this, lane, selected.Priority);
                grants ??= new List<(ConcurrencyWaiter, ConcurrencyLease, CancellationTokenRegistration)>();
                grants.Add((selected, lease, reg));
            }

            SetLaneInteractiveWaiterCount(lane, laneState.InteractiveWaiters.Count);
            return grants;
        }

        private static ConcurrencyWaiter? DequeueFirstLiveConcurrencyWaiterLocked(LinkedList<ConcurrencyWaiter> queue)
        {
            while (queue.First != null)
            {
                var node = queue.First;
                queue.RemoveFirst();
                var candidate = node.Value;
                candidate.Node = null;
                if (!candidate.Completed)
                {
                    return candidate;
                }
            }

            return null;
        }

        private static void CompleteMemoryGrants(List<(MemoryWaiter Waiter, MemoryLease Lease, CancellationTokenRegistration Registration)> grants)
        {
            for (int i = 0; i < grants.Count; i++)
            {
                var (waiter, lease, reg) = grants[i];
                reg.Dispose();
                if (!waiter.Tcs.TrySetResult(lease))
                {
                    // Waiter was already canceled or disposed; return the lease immediately so nothing leaks.
                    lease.Dispose();
                }
            }
        }

        private static void CompleteConcurrencyGrants(List<(ConcurrencyWaiter Waiter, ConcurrencyLease Lease, CancellationTokenRegistration Registration)> grants)
        {
            for (int i = 0; i < grants.Count; i++)
            {
                var (waiter, lease, reg) = grants[i];
                reg.Dispose();
                if (!waiter.Tcs.TrySetResult(lease))
                {
                    lease.Dispose();
                }
            }
        }

        private void CancelMemoryWaiter(MemoryWaiter waiter, CancellationToken token)
        {
            bool removed = false;
            CancellationTokenRegistration reg = default;
            lock (_memoryGate)
            {
                if (!waiter.Completed && waiter.Node != null)
                {
                    var queue = waiter.Priority == WorkPriority.Interactive
                        ? _interactiveMemoryWaiters
                        : _batchMemoryWaiters;
                    queue.Remove(waiter.Node);
                    waiter.Node = null;
                    waiter.Completed = true;
                    reg = waiter.CancellationRegistration;
                    waiter.CancellationRegistration = default;
                    if (waiter.Priority == WorkPriority.Interactive)
                    {
                        Volatile.Write(ref _memoryInteractiveWaiterCount, _interactiveMemoryWaiters.Count);
                    }

                    removed = true;
                }
            }

            if (removed)
            {
                reg.Dispose();
                waiter.Tcs.TrySetCanceled(token);
                if (waiter.Priority == WorkPriority.Interactive)
                {
                    NotifyInteractiveWaitersHint();
                }
            }
        }

        private void CancelConcurrencyWaiter(ConcurrencyWaiter waiter, CancellationToken token)
        {
            bool removed = false;
            CancellationTokenRegistration reg = default;
            var laneState = GetLaneState(waiter.Lane);
            lock (laneState.Gate)
            {
                if (!waiter.Completed && waiter.Node != null)
                {
                    var queue = waiter.Priority == WorkPriority.Interactive
                        ? laneState.InteractiveWaiters
                        : laneState.BatchWaiters;
                    queue.Remove(waiter.Node);
                    waiter.Node = null;
                    waiter.Completed = true;
                    reg = waiter.CancellationRegistration;
                    waiter.CancellationRegistration = default;
                    if (waiter.Priority == WorkPriority.Interactive)
                    {
                        SetLaneInteractiveWaiterCount(waiter.Lane, laneState.InteractiveWaiters.Count);
                    }

                    removed = true;
                }
            }

            if (removed)
            {
                reg.Dispose();
                waiter.Tcs.TrySetCanceled(token);
                if (waiter.Priority == WorkPriority.Interactive)
                {
                    NotifyInteractiveWaitersHint();
                }
            }
        }

        private void SetLaneInteractiveWaiterCount(ConcurrencyLane lane, int count)
        {
            if (lane == ConcurrencyLane.Cpu)
            {
                Volatile.Write(ref _cpuInteractiveWaiterCount, count);
            }
            else if (lane == ConcurrencyLane.Io)
            {
                Volatile.Write(ref _ioInteractiveWaiterCount, count);
            }
        }

        private int GetTotalInteractiveWaiterCount()
        {
            return Volatile.Read(ref _memoryInteractiveWaiterCount)
                + Volatile.Read(ref _cpuInteractiveWaiterCount)
                + Volatile.Read(ref _ioInteractiveWaiterCount);
        }

        private void NotifyInteractiveWaitersHint()
        {
            GlobalWorkloadCoordinator? coordinator;
            bool shouldWake = false;

            lock (_coordinatorHintGate)
            {
                coordinator = _workloadCoordinator;
                if (coordinator == null)
                {
                    return;
                }

                int desired = GetTotalInteractiveWaiterCount();
                int delta = desired - _reportedExternalInteractiveWaiters;
                if (delta == 0)
                {
                    return;
                }

                _reportedExternalInteractiveWaiters = desired;
                shouldWake = coordinator.ApplyExternalInteractiveWaitersDelta(delta);
            }

            if (shouldWake)
            {
                coordinator.WakeGlobalWaitersIfPending();
            }
        }

        private static void ValidateBytesAndCategory(long bytes, MemoryBudgetCategory category)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Requested memory bytes cannot be negative.");
            }

            if ((int)category < 0 || (int)category >= CategoryCount)
            {
                throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown memory budget category.");
            }
        }

        private static bool TryGetBucketIndex(int minimumLength, out int bucketIndex, out int bucketSize)
        {
            if (minimumLength <= 0 || minimumLength > (1 << MaxBucketShift))
            {
                bucketIndex = -1;
                bucketSize = 0;
                return false;
            }

            int minSize = 1 << MinBucketShift;
            if (minimumLength <= minSize)
            {
                bucketIndex = 0;
                bucketSize = minSize;
                return true;
            }

            uint rounded = BitOperations.RoundUpToPowerOf2((uint)minimumLength);
            int shift = BitOperations.TrailingZeroCount(rounded);
            if (shift > MaxBucketShift)
            {
                bucketIndex = -1;
                bucketSize = 0;
                return false;
            }

            bucketIndex = shift - MinBucketShift;
            bucketSize = (int)rounded;
            return true;
        }

        private static bool TryGetExactBucketIndex(int exactLength, out int bucketIndex)
        {
            if (exactLength < (1 << MinBucketShift) || exactLength > (1 << MaxBucketShift) || !BitOperations.IsPow2(exactLength))
            {
                bucketIndex = -1;
                return false;
            }

            bucketIndex = BitOperations.TrailingZeroCount((uint)exactLength) - MinBucketShift;
            return true;
        }

        public void Dispose()
        {
            List<(MemoryWaiter Waiter, CancellationTokenRegistration Registration)>? memoryWaiters = null;
            List<(ConcurrencyWaiter Waiter, CancellationTokenRegistration Registration)>? concurrencyWaiters = null;

            lock (_memoryGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                memoryWaiters = new List<(MemoryWaiter, CancellationTokenRegistration)>(_interactiveMemoryWaiters.Count + _batchMemoryWaiters.Count);
                CollectAndClearMemoryWaitersLocked(_interactiveMemoryWaiters, memoryWaiters);
                CollectAndClearMemoryWaitersLocked(_batchMemoryWaiters, memoryWaiters);
                Volatile.Write(ref _memoryInteractiveWaiterCount, 0);
            }

            concurrencyWaiters = new List<(ConcurrencyWaiter, CancellationTokenRegistration)>();
            lock (_cpuLane.Gate)
            {
                CollectAndClearConcurrencyWaitersLocked(_cpuLane.InteractiveWaiters, concurrencyWaiters);
                CollectAndClearConcurrencyWaitersLocked(_cpuLane.BatchWaiters, concurrencyWaiters);
                Volatile.Write(ref _cpuInteractiveWaiterCount, 0);
            }

            lock (_ioLane.Gate)
            {
                CollectAndClearConcurrencyWaitersLocked(_ioLane.InteractiveWaiters, concurrencyWaiters);
                CollectAndClearConcurrencyWaitersLocked(_ioLane.BatchWaiters, concurrencyWaiters);
                Volatile.Write(ref _ioInteractiveWaiterCount, 0);
            }

            lock (_poolGate)
            {
                for (int i = 0; i < BucketCount; i++)
                {
                    _poolBuckets[i].Clear();
                }

                _pooledBufferRetainedBytes = 0;
            }

            NotifyInteractiveWaitersHint();

            var disposedEx = new ObjectDisposedException(nameof(MemoryBudgetTracker));
            if (memoryWaiters != null)
            {
                foreach (var (w, reg) in memoryWaiters)
                {
                    reg.Dispose();
                    w.Tcs.TrySetException(disposedEx);
                }
            }

            foreach (var (w, reg) in concurrencyWaiters)
            {
                reg.Dispose();
                w.Tcs.TrySetException(disposedEx);
            }
        }

        private static void CollectAndClearMemoryWaitersLocked(
            LinkedList<MemoryWaiter> queue,
            List<(MemoryWaiter Waiter, CancellationTokenRegistration Registration)> target)
        {
            while (queue.First != null)
            {
                var w = queue.First.Value;
                queue.RemoveFirst();
                w.Node = null;
                if (!w.Completed)
                {
                    w.Completed = true;
                    var reg = w.CancellationRegistration;
                    w.CancellationRegistration = default;
                    target.Add((w, reg));
                }
            }
        }

        private static void CollectAndClearConcurrencyWaitersLocked(
            LinkedList<ConcurrencyWaiter> queue,
            List<(ConcurrencyWaiter Waiter, CancellationTokenRegistration Registration)> target)
        {
            while (queue.First != null)
            {
                var w = queue.First.Value;
                queue.RemoveFirst();
                w.Node = null;
                if (!w.Completed)
                {
                    w.Completed = true;
                    var reg = w.CancellationRegistration;
                    w.CancellationRegistration = default;
                    target.Add((w, reg));
                }
            }
        }
    }

    /// <summary>
    /// Durable, atomic checkpoint manifest allowing long-running operations (indexing, scanning, batch export)
    /// to resume safely when previously completed items remain consistent and identifiable.
    /// </summary>
    public sealed class OperationResumeCheckpoint
    {
        public const int CurrentFormatVersion = 1;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public int FormatVersion { get; init; } = CurrentFormatVersion;
        public string OperationId { get; init; } = string.Empty;
        public string InputFingerprint { get; init; } = string.Empty;
        public string SchemaOrDecoderVersion { get; init; } = string.Empty;
        public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;
        public int TotalItems { get; init; }
        public Dictionary<string, string> CompletedItemDigests { get; init; } = new(StringComparer.Ordinal);

        public bool CanResumeFor(string operationId, string inputFingerprint, string schemaOrDecoderVersion)
        {
            return FormatVersion == CurrentFormatVersion
                && string.Equals(OperationId, operationId, StringComparison.Ordinal)
                && string.Equals(InputFingerprint, inputFingerprint, StringComparison.Ordinal)
                && string.Equals(SchemaOrDecoderVersion, schemaOrDecoderVersion, StringComparison.Ordinal);
        }

        public bool IsItemCompleted(string itemKey, string expectedDigest)
        {
            return !string.IsNullOrEmpty(itemKey)
                && CompletedItemDigests.TryGetValue(itemKey, out var recorded)
                && string.Equals(recorded, expectedDigest, StringComparison.Ordinal);
        }

        public void SaveAtomic(string checkpointPath)
        {
            if (string.IsNullOrWhiteSpace(checkpointPath))
            {
                throw new ArgumentException("Checkpoint path must not be empty.", nameof(checkpointPath));
            }

            var fullPath = Path.GetFullPath(checkpointPath);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions), Utf8NoBom);
                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
            }
        }

        public static bool TryLoad(string checkpointPath, out OperationResumeCheckpoint? checkpoint)
        {
            checkpoint = null;
            if (string.IsNullOrWhiteSpace(checkpointPath) || !File.Exists(checkpointPath))
            {
                return false;
            }

            try
            {
                var json = File.ReadAllText(checkpointPath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<OperationResumeCheckpoint>(json, JsonOptions);
                if (loaded == null
                    || loaded.FormatVersion != CurrentFormatVersion
                    || string.IsNullOrWhiteSpace(loaded.OperationId))
                {
                    return false;
                }

                checkpoint = loaded;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
