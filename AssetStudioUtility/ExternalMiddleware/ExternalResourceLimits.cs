#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace AssetStudio.ExternalMiddleware
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExternalResourceLimitKind
    {
        NestingDepth = 0,
        DecompressedBytes = 1,
        DecompressionRatio = 2,
        ContainerSizeBytes = 3,
        EntryCount = 4,
        MediaDurationSeconds = 5
    }

    public sealed class ExternalResourceLimitException : IOException
    {
        public ExternalResourceLimitKind LimitKind { get; }
        public double ObservedValue { get; }
        public double LimitValue { get; }
        public string? Context { get; }

        public ExternalResourceLimitException(
            ExternalResourceLimitKind limitKind,
            double observedValue,
            double limitValue,
            string? context = null)
            : base(FormatMessage(limitKind, observedValue, limitValue, context))
        {
            LimitKind = limitKind;
            ObservedValue = observedValue;
            LimitValue = limitValue;
            Context = context;
        }

        private static string FormatMessage(
            ExternalResourceLimitKind limitKind,
            double observedValue,
            double limitValue,
            string? context)
        {
            string prefix = string.IsNullOrWhiteSpace(context) ? "External resource" : context;
            return $"{prefix} exceeded {limitKind} limit: observed {observedValue}, maximum allowed {limitValue}.";
        }
    }

    public sealed class ExternalResourceLimits
    {
        public const int DefaultMaxNestingDepth = 16;
        public const long DefaultMaxDecompressedBytes = 512L * 1024 * 1024;
        public const double DefaultMaxDecompressionRatio = 100.0;

        /// <summary>
        /// No container-size cap by default: real games ship multi-GB .awb/.bank/.usm/.mp4 archives, and the
        /// streaming readers handle them without loading the whole file. Parsers bound every allocation by the
        /// bytes actually present, so a tiny corrupt file cannot trigger a large allocation either way.
        /// </summary>
        public const long DefaultMaxContainerSizeBytes = long.MaxValue;
        public const int DefaultMaxEntryCount = 131_072;
        public const double DefaultMaxMediaDurationSeconds = 86_400.0;

        public static ExternalResourceLimits Default { get; } = new();

        public int MaxNestingDepth { get; init; } = DefaultMaxNestingDepth;
        public long MaxDecompressedBytes { get; init; } = DefaultMaxDecompressedBytes;
        public double MaxDecompressionRatio { get; init; } = DefaultMaxDecompressionRatio;
        public long MaxContainerSizeBytes { get; init; } = DefaultMaxContainerSizeBytes;
        public int MaxEntryCount { get; init; } = DefaultMaxEntryCount;
        public double MaxMediaDurationSeconds { get; init; } = DefaultMaxMediaDurationSeconds;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureWithinSizeLimit(long sizeBytes, string? context = null)
        {
            if (sizeBytes < 0 || (MaxContainerSizeBytes > 0 && sizeBytes > MaxContainerSizeBytes))
            {
                ThrowLimitExceeded(ExternalResourceLimitKind.ContainerSizeBytes, sizeBytes, MaxContainerSizeBytes, context);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureWithinDecompressedSizeLimit(long decompressedBytes, long compressedBytes = 0, string? context = null)
        {
            if (decompressedBytes < 0 || (MaxDecompressedBytes > 0 && decompressedBytes > MaxDecompressedBytes))
            {
                ThrowLimitExceeded(ExternalResourceLimitKind.DecompressedBytes, decompressedBytes, MaxDecompressedBytes, context);
            }

            if (MaxDecompressionRatio > 0 && compressedBytes > 0 && decompressedBytes > 0)
            {
                double ratio = (double)decompressedBytes / compressedBytes;
                if (ratio > MaxDecompressionRatio)
                {
                    ThrowLimitExceeded(ExternalResourceLimitKind.DecompressionRatio, ratio, MaxDecompressionRatio, context);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureWithinNestingLimit(int depth, string? context = null)
        {
            if (depth < 0 || (MaxNestingDepth > 0 && depth > MaxNestingDepth))
            {
                ThrowLimitExceeded(ExternalResourceLimitKind.NestingDepth, depth, MaxNestingDepth, context);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureWithinEntryLimit(long entryCount, string? context = null)
        {
            if (entryCount < 0 || (MaxEntryCount > 0 && entryCount > MaxEntryCount))
            {
                ThrowLimitExceeded(ExternalResourceLimitKind.EntryCount, entryCount, MaxEntryCount, context);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureWithinDurationLimit(double durationSeconds, string? context = null)
        {
            if (double.IsNaN(durationSeconds)
                || double.IsInfinity(durationSeconds)
                || durationSeconds < 0
                || (MaxMediaDurationSeconds > 0 && durationSeconds > MaxMediaDurationSeconds))
            {
                ThrowLimitExceeded(ExternalResourceLimitKind.MediaDurationSeconds, durationSeconds, MaxMediaDurationSeconds, context);
            }
        }

        private static void ThrowLimitExceeded(
            ExternalResourceLimitKind kind,
            double observed,
            double limit,
            string? context)
        {
            throw new ExternalResourceLimitException(kind, observed, limit, context);
        }
    }
}
