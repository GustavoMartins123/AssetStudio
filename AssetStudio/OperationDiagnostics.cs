#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    /// <summary>
    /// High-level outcome status for core asset loading, decoding, inspection, and export operations.
    /// </summary>
    public enum AssetOperationStatus
    {
        Succeeded,
        Partial,
        Failed,
        Canceled,
        UnsupportedFormat
    }

    /// <summary>
    /// Pipeline stage at which a diagnostic event occurred.
    /// </summary>
    public enum AssetOperationStage
    {
        Read,
        Decompression,
        ReferenceResolution,
        Decoding,
        Export,
        Rendering,
        Write
    }

    /// <summary>
    /// Severity level of an <see cref="AssetDiagnostic"/> entry.
    /// </summary>
    public enum AssetDiagnosticSeverity
    {
        Info,
        Warning,
        Error
    }

    /// <summary>
    /// Stable, machine-readable diagnostic codes emitted across core reading, decompression,
    /// decoding, reference resolution, and output stages.
    /// </summary>
    public static class AssetDiagnosticCode
    {
        public const string ReadTruncated = "AS_READ_TRUNCATED";
        public const string ReadFailed = "AS_READ_FAILED";
        public const string DecompressLimitExceeded = "AS_DECOMPRESS_LIMIT_EXCEEDED";
        public const string DecompressCorrupt = "AS_DECOMPRESS_CORRUPT";
        public const string FormatUnsupported = "AS_FORMAT_UNSUPPORTED";
        public const string VersionIncompatible = "AS_VERSION_INCOMPATIBLE";
        public const string NestingDepthExceeded = "AS_NESTING_DEPTH_EXCEEDED";
        public const string NestedVolumeExceeded = "AS_NESTED_VOLUME_EXCEEDED";
        public const string ObjectBoundsExceeded = "AS_OBJECT_BOUNDS_EXCEEDED";
        public const string TypeTreeDepthExceeded = "AS_TYPETREE_DEPTH_EXCEEDED";
        public const string TypeTreeMissing = "AS_TYPETREE_MISSING";
        public const string ReferenceUnresolved = "AS_REFERENCE_UNRESOLVED";
        public const string DecodeFailed = "AS_DECODE_FAILED";
        public const string OperationCanceled = "AS_OPERATION_CANCELED";
        public const string WriteFailed = "AS_WRITE_FAILED";
        public const string LimitExceeded = "AS_LIMIT_EXCEEDED";
        public const string DiskSpaceInsufficient = "AS_DISK_SPACE_INSUFFICIENT";
    }

    /// <summary>
    /// Immutable structured diagnostic describing an event, warning, or error encountered during an asset operation.
    /// </summary>
    public sealed record AssetDiagnostic(
        string Code,
        AssetOperationStage Stage,
        AssetDiagnosticSeverity Severity,
        string Message,
        string? FilePath = null,
        long? ObjectPathId = null,
        ClassIDType? AssetType = null,
        string? EngineVersion = null,
        long? ByteOffset = null);

    /// <summary>
    /// Structured result for an asset operation carrying its terminal <see cref="AssetOperationStatus"/>
    /// and immutable list of <see cref="AssetDiagnostic"/> records.
    /// </summary>
    public class AssetOperationResult
    {
        public AssetOperationStatus Status { get; }
        public IReadOnlyList<AssetDiagnostic> Diagnostics { get; }

        public bool IsSuccess => Status == AssetOperationStatus.Succeeded;
        public bool IsPartial => Status == AssetOperationStatus.Partial;
        public bool IsFailed => Status == AssetOperationStatus.Failed;
        public bool IsCanceled => Status == AssetOperationStatus.Canceled;
        public bool IsUnsupportedFormat => Status == AssetOperationStatus.UnsupportedFormat;
        public bool HasErrors => Diagnostics.Any(static d => d.Severity == AssetDiagnosticSeverity.Error);
        public bool HasWarnings => Diagnostics.Any(static d => d.Severity == AssetDiagnosticSeverity.Warning);

        public AssetOperationResult(AssetOperationStatus status, IReadOnlyList<AssetDiagnostic>? diagnostics = null)
        {
            Status = status;
            Diagnostics = FreezeDiagnostics(diagnostics);
        }

        public static AssetOperationResult Succeeded(IReadOnlyList<AssetDiagnostic>? diagnostics = null) =>
            new(AssetOperationStatus.Succeeded, diagnostics);

        public static AssetOperationResult Partial(IReadOnlyList<AssetDiagnostic>? diagnostics = null) =>
            new(AssetOperationStatus.Partial, diagnostics);

        public static AssetOperationResult Failed(IReadOnlyList<AssetDiagnostic>? diagnostics = null) =>
            new(AssetOperationStatus.Failed, diagnostics);

        public static AssetOperationResult Failed(AssetDiagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            return new(AssetOperationStatus.Failed, new[] { diagnostic });
        }

        public static AssetOperationResult Canceled(IReadOnlyList<AssetDiagnostic>? diagnostics = null) =>
            new(AssetOperationStatus.Canceled, diagnostics);

        public static AssetOperationResult Canceled(
            string message,
            AssetOperationStage stage = AssetOperationStage.Read,
            string? filePath = null)
        {
            var diagnostic = new AssetDiagnostic(
                AssetDiagnosticCode.OperationCanceled,
                stage,
                AssetDiagnosticSeverity.Info,
                string.IsNullOrWhiteSpace(message) ? "Operation was canceled." : message,
                FilePath: filePath);
            return new(AssetOperationStatus.Canceled, new[] { diagnostic });
        }

        public static AssetOperationResult UnsupportedFormat(IReadOnlyList<AssetDiagnostic>? diagnostics = null) =>
            new(AssetOperationStatus.UnsupportedFormat, diagnostics);

        public static AssetOperationResult UnsupportedFormat(AssetDiagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            return new(AssetOperationStatus.UnsupportedFormat, new[] { diagnostic });
        }

        protected static IReadOnlyList<AssetDiagnostic> FreezeDiagnostics(IReadOnlyList<AssetDiagnostic>? diagnostics)
        {
            if (diagnostics == null || diagnostics.Count == 0)
            {
                return Array.Empty<AssetDiagnostic>();
            }

            var copy = new AssetDiagnostic[diagnostics.Count];
            for (int i = 0; i < diagnostics.Count; i++)
            {
                copy[i] = diagnostics[i];
            }

            return Array.AsReadOnly(copy);
        }
    }

    /// <summary>
    /// Structured result for an asset operation producing an optional value of type <typeparamref name="T"/>.
    /// </summary>
    public sealed class AssetOperationResult<T> : AssetOperationResult
    {
        public T? Value { get; }

        public AssetOperationResult(
            AssetOperationStatus status,
            T? value,
            IReadOnlyList<AssetDiagnostic>? diagnostics = null)
            : base(status, diagnostics)
        {
            Value = value;
        }

        public static AssetOperationResult<T> Succeeded(T value, IReadOnlyList<AssetDiagnostic>? diagnostics = null) =>
            new(AssetOperationStatus.Succeeded, value, diagnostics);

        public static AssetOperationResult<T> Partial(T value, IReadOnlyList<AssetDiagnostic>? diagnostics = null) =>
            new(AssetOperationStatus.Partial, value, diagnostics);

        public static AssetOperationResult<T> Failed(IReadOnlyList<AssetDiagnostic>? diagnostics = null, T? value = default) =>
            new(AssetOperationStatus.Failed, value, diagnostics);

        public static AssetOperationResult<T> Failed(AssetDiagnostic diagnostic, T? value = default)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            return new(AssetOperationStatus.Failed, value, new[] { diagnostic });
        }

        public static AssetOperationResult<T> Canceled(IReadOnlyList<AssetDiagnostic>? diagnostics = null, T? value = default) =>
            new(AssetOperationStatus.Canceled, value, diagnostics);

        public static AssetOperationResult<T> Canceled(
            string message,
            AssetOperationStage stage = AssetOperationStage.Read,
            string? filePath = null,
            T? value = default)
        {
            var diagnostic = new AssetDiagnostic(
                AssetDiagnosticCode.OperationCanceled,
                stage,
                AssetDiagnosticSeverity.Info,
                string.IsNullOrWhiteSpace(message) ? "Operation was canceled." : message,
                FilePath: filePath);
            return new(AssetOperationStatus.Canceled, value, new[] { diagnostic });
        }

        public static AssetOperationResult<T> UnsupportedFormat(IReadOnlyList<AssetDiagnostic>? diagnostics = null, T? value = default) =>
            new(AssetOperationStatus.UnsupportedFormat, value, diagnostics);

        public static AssetOperationResult<T> UnsupportedFormat(AssetDiagnostic diagnostic, T? value = default)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            return new(AssetOperationStatus.UnsupportedFormat, value, new[] { diagnostic });
        }
    }

    /// <summary>
    /// Immutable, validated resource and recursion safety limits enforced when reading containers,
    /// decompressing blocks, and traversing TypeTrees.
    /// </summary>
    public sealed class AssetReaderLimits
    {
        public const long DefaultMaxBlockDecompressedBytes = long.MaxValue;
        public const long DefaultMaxBundleTotalDecompressedBytes = long.MaxValue;
        public const int DefaultMaxTypeTreeDepth = 128;
        public const int DefaultMaxCollectionElements = 16_000_000;
        public const int DefaultMaxEmptyStructElements = 1024;
        public const int DefaultMaxObjectCount = 10_000_000;
        public const int DefaultMaxContainerNestingDepth = 4;
        public const long DefaultMaxNestedContainerExtractedBytes = long.MaxValue;

        private readonly long _maxBlockDecompressedBytes = DefaultMaxBlockDecompressedBytes;
        private readonly long _maxBundleTotalDecompressedBytes = DefaultMaxBundleTotalDecompressedBytes;
        private readonly int _maxTypeTreeDepth = DefaultMaxTypeTreeDepth;
        private readonly int? _maxCollectionElements;
        private readonly int? _maxEmptyStructElements;
        private readonly int _maxObjectCount = DefaultMaxObjectCount;
        private readonly int _maxContainerNestingDepth = DefaultMaxContainerNestingDepth;
        private readonly long _maxNestedContainerExtractedBytes = DefaultMaxNestedContainerExtractedBytes;

        /// <summary>
        /// Shared default safety limits suitable for standard Unity assets and bundles.
        /// </summary>
        public static AssetReaderLimits Default { get; } = new();

        public long MaxBlockDecompressedBytes
        {
            get => _maxBlockDecompressedBytes;
            init => _maxBlockDecompressedBytes = ValidatePositive(value, nameof(MaxBlockDecompressedBytes));
        }

        public long MaxBundleTotalDecompressedBytes
        {
            get => _maxBundleTotalDecompressedBytes;
            init => _maxBundleTotalDecompressedBytes = ValidatePositive(value, nameof(MaxBundleTotalDecompressedBytes));
        }

        public int MaxTypeTreeDepth
        {
            get => _maxTypeTreeDepth;
            init => _maxTypeTreeDepth = ValidatePositive(value, nameof(MaxTypeTreeDepth));
        }

        public int MaxCollectionElements
        {
            get => _maxCollectionElements ?? DefaultMaxCollectionElements;
            init => _maxCollectionElements = ValidatePositive(value, nameof(MaxCollectionElements));
        }

        // A contiguous payload is bounded by the serialized object. An explicitly
        // configured count still applies to both packed and expanded collections.
        internal int MaxPackedCollectionElements => _maxCollectionElements ?? Array.MaxLength;

        /// <summary>
        /// Limits repeated elements with no known serialized width. Setting this limit also
        /// applies it to elements the TypeTree proves occupy zero bytes.
        /// </summary>
        public int MaxEmptyStructElements
        {
            get => _maxEmptyStructElements ?? DefaultMaxEmptyStructElements;
            init => _maxEmptyStructElements = ValidatePositive(value, nameof(MaxEmptyStructElements));
        }

        internal int? ExplicitMaxEmptyStructElements => _maxEmptyStructElements;

        public int MaxObjectCount
        {
            get => _maxObjectCount;
            init => _maxObjectCount = ValidatePositive(value, nameof(MaxObjectCount));
        }

        public int MaxContainerNestingDepth
        {
            get => _maxContainerNestingDepth;
            init => _maxContainerNestingDepth = ValidatePositive(value, nameof(MaxContainerNestingDepth));
        }

        public long MaxNestedContainerExtractedBytes
        {
            get => _maxNestedContainerExtractedBytes;
            init => _maxNestedContainerExtractedBytes = ValidatePositive(value, nameof(MaxNestedContainerExtractedBytes));
        }

        public AssetReaderLimits()
        {
        }

        public AssetReaderLimits(
            long maxBlockDecompressedBytes, long maxBundleTotalDecompressedBytes,
            int maxTypeTreeDepth, int maxCollectionElements, int maxEmptyStructElements,
            int maxObjectCount, int maxContainerNestingDepth, long maxNestedContainerExtractedBytes)
            : this(maxBlockDecompressedBytes, maxBundleTotalDecompressedBytes, maxTypeTreeDepth,
                   (int?)maxCollectionElements, maxEmptyStructElements, maxObjectCount,
                   maxContainerNestingDepth, maxNestedContainerExtractedBytes)
        {
        }

        public AssetReaderLimits(
            long maxBlockDecompressedBytes, long maxBundleTotalDecompressedBytes,
            int maxTypeTreeDepth, int? maxCollectionElements, int maxEmptyStructElements,
            int maxObjectCount, int maxContainerNestingDepth, long maxNestedContainerExtractedBytes)
            : this(maxBlockDecompressedBytes, maxBundleTotalDecompressedBytes, maxTypeTreeDepth,
                   maxCollectionElements, (int?)maxEmptyStructElements, maxObjectCount,
                   maxContainerNestingDepth, maxNestedContainerExtractedBytes)
        {
        }

        public AssetReaderLimits(
            long maxBlockDecompressedBytes = DefaultMaxBlockDecompressedBytes,
            long maxBundleTotalDecompressedBytes = DefaultMaxBundleTotalDecompressedBytes,
            int maxTypeTreeDepth = DefaultMaxTypeTreeDepth,
            int? maxCollectionElements = null,
            int? maxEmptyStructElements = null,
            int maxObjectCount = DefaultMaxObjectCount,
            int maxContainerNestingDepth = DefaultMaxContainerNestingDepth,
            long maxNestedContainerExtractedBytes = DefaultMaxNestedContainerExtractedBytes)
        {
            MaxBlockDecompressedBytes = maxBlockDecompressedBytes;
            MaxBundleTotalDecompressedBytes = maxBundleTotalDecompressedBytes;
            MaxTypeTreeDepth = maxTypeTreeDepth;
            if (maxCollectionElements.HasValue)
                MaxCollectionElements = maxCollectionElements.Value;
            if (maxEmptyStructElements.HasValue)
                MaxEmptyStructElements = maxEmptyStructElements.Value;
            MaxObjectCount = maxObjectCount;
            MaxContainerNestingDepth = maxContainerNestingDepth;
            MaxNestedContainerExtractedBytes = maxNestedContainerExtractedBytes;
        }

        public AssetReaderLimits With(
            long? maxBlockDecompressedBytes = null,
            long? maxBundleTotalDecompressedBytes = null,
            int? maxTypeTreeDepth = null,
            int? maxCollectionElements = null,
            int? maxEmptyStructElements = null,
            int? maxObjectCount = null,
            int? maxContainerNestingDepth = null,
            long? maxNestedContainerExtractedBytes = null)
        {
            return new AssetReaderLimits(
                maxBlockDecompressedBytes ?? MaxBlockDecompressedBytes,
                maxBundleTotalDecompressedBytes ?? MaxBundleTotalDecompressedBytes,
                maxTypeTreeDepth ?? MaxTypeTreeDepth,
                maxCollectionElements ?? _maxCollectionElements,
                maxEmptyStructElements ?? _maxEmptyStructElements,
                maxObjectCount ?? MaxObjectCount,
                maxContainerNestingDepth ?? MaxContainerNestingDepth,
                maxNestedContainerExtractedBytes ?? MaxNestedContainerExtractedBytes);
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
    }

    /// <summary>
    /// Internal factory attaching structured diagnostic metadata to standard <see cref="InvalidDataException"/>
    /// instances for limit violations without changing the thrown exception type.
    /// </summary>
    internal static class AssetLimitViolation
    {
        private const string DiagnosticCodeKey = "AssetStudio.DiagnosticCode";
        private const string StageKey = "AssetStudio.Stage";
        private const string FilePathKey = "AssetStudio.FilePath";
        private const string ByteOffsetKey = "AssetStudio.ByteOffset";

        public static InvalidDataException Create(
            string diagnosticCode,
            AssetOperationStage stage,
            string message,
            string? filePath = null,
            long? byteOffset = null,
            Exception? innerException = null)
        {
            var ex = innerException == null
                ? new InvalidDataException(message)
                : new InvalidDataException(message, innerException);
            Annotate(ex, diagnosticCode, stage, filePath, byteOffset);
            return ex;
        }

        public static IOException CreateIOException(
            string diagnosticCode,
            AssetOperationStage stage,
            string message,
            string? filePath = null)
        {
            var ex = new IOException(message);
            Annotate(ex, diagnosticCode, stage, filePath, null);
            return ex;
        }

        private static void Annotate(Exception ex, string diagnosticCode, AssetOperationStage stage, string? filePath, long? byteOffset)
        {
            ex.Data[DiagnosticCodeKey] = diagnosticCode;
            ex.Data[StageKey] = stage;
            if (filePath != null)
            {
                ex.Data[FilePathKey] = filePath;
            }
            if (byteOffset.HasValue)
            {
                ex.Data[ByteOffsetKey] = byteOffset.Value;
            }
        }

        public static bool TryExtract(
            Exception error,
            out string diagnosticCode,
            out AssetOperationStage stage,
            out string? filePath,
            out long? byteOffset)
        {
            if (error?.Data != null
                && error.Data[DiagnosticCodeKey] is string code
                && !string.IsNullOrEmpty(code))
            {
                diagnosticCode = code;
                stage = error.Data[StageKey] is AssetOperationStage s ? s : AssetOperationStage.Read;
                filePath = error.Data[FilePathKey] as string;
                byteOffset = error.Data[ByteOffsetKey] is long offset ? offset : null;
                return true;
            }

            diagnosticCode = string.Empty;
            stage = AssetOperationStage.Read;
            filePath = null;
            byteOffset = null;
            return false;
        }
    }
}
