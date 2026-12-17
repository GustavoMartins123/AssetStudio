#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Extensions;

/// <summary>
/// Semantic version used for public extension SDK API negotiation and extension package versioning.
/// </summary>
public readonly record struct ExtensionApiVersion : IComparable<ExtensionApiVersion>
{
    /// <summary>
    /// Current stable host SDK API version.
    /// </summary>
    public static readonly ExtensionApiVersion CurrentApiVersion = new(1, 0, 0);

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string? PreRelease { get; }

    public ExtensionApiVersion(int major, int minor, int patch, string? preRelease = null)
    {
        if (major < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(major), "Major version cannot be negative.");
        }

        if (minor < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minor), "Minor version cannot be negative.");
        }

        if (patch < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(patch), "Patch version cannot be negative.");
        }

        if (preRelease is not null)
        {
            if (string.IsNullOrWhiteSpace(preRelease))
            {
                throw new ArgumentException("Pre-release label cannot be empty or whitespace.", nameof(preRelease));
            }

            foreach (char ch in preRelease)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not '.' and not '-')
                {
                    throw new ArgumentException($"Invalid character '{ch}' in pre-release label.", nameof(preRelease));
                }
            }
        }

        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = preRelease;
    }

    /// <summary>
    /// Checks whether this host API version is compatible with an extension's declared
    /// minimum and optional maximum API versions using semantic versioning rules.
    /// </summary>
    public bool IsCompatible(ExtensionApiVersion minApiVersion, ExtensionApiVersion? maxApiVersion = null)
    {
        return ExtensionApiCompatibility.IsCompatible(this, minApiVersion, maxApiVersion);
    }

    public int CompareTo(ExtensionApiVersion other)
    {
        int majorCmp = Major.CompareTo(other.Major);
        if (majorCmp != 0)
        {
            return majorCmp;
        }

        int minorCmp = Minor.CompareTo(other.Minor);
        if (minorCmp != 0)
        {
            return minorCmp;
        }

        int patchCmp = Patch.CompareTo(other.Patch);
        if (patchCmp != 0)
        {
            return patchCmp;
        }

        bool thisIsPre = PreRelease is not null;
        bool otherIsPre = other.PreRelease is not null;
        if (!thisIsPre && !otherIsPre)
        {
            return 0;
        }

        if (!thisIsPre)
        {
            return 1;
        }

        if (!otherIsPre)
        {
            return -1;
        }

        return string.CompareOrdinal(PreRelease, other.PreRelease);
    }

    public static bool operator <(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) < 0;
    public static bool operator <=(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) > 0;
    public static bool operator >=(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) >= 0;

    public override string ToString()
    {
        return PreRelease is null
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{PreRelease}";
    }

    public static bool TryParse(string? text, out ExtensionApiVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        string corePart = trimmed;
        string? preRelease = null;

        int dashIndex = trimmed.IndexOf('-');
        if (dashIndex >= 0)
        {
            corePart = trimmed.Substring(0, dashIndex);
            preRelease = trimmed.Substring(dashIndex + 1);
            if (string.IsNullOrWhiteSpace(preRelease))
            {
                return false;
            }

            foreach (char ch in preRelease)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not '.' and not '-')
                {
                    return false;
                }
            }
        }

        string[] parts = corePart.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        if (!TryParseNonNegativeInt(parts[0], out int major)
            || !TryParseNonNegativeInt(parts[1], out int minor)
            || !TryParseNonNegativeInt(parts[2], out int patch))
        {
            return false;
        }

        version = new ExtensionApiVersion(major, minor, patch, preRelease);
        return true;
    }

    public static ExtensionApiVersion Parse(string text)
    {
        if (!TryParse(text, out ExtensionApiVersion version))
        {
            throw new FormatException($"Invalid semantic version '{text}'. Expected 'MAJOR.MINOR.PATCH[-prerelease]'.");
        }

        return version;
    }

    private static bool TryParseNonNegativeInt(string token, out int value)
    {
        value = 0;
        if (token.Length == 0 || (token.Length > 1 && token[0] == '0'))
        {
            return false;
        }

        foreach (char ch in token)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0;
    }
}

/// <summary>
/// Deterministic semantic-version compatibility evaluator for capability negotiation.
/// </summary>
public static class ExtensionApiCompatibility
{
    /// <summary>
    /// Evaluates whether <paramref name="hostVersion"/> satisfies the declared API range.
    /// Major version must match to guarantee binary and contract compatibility.
    /// </summary>
    public static bool IsCompatible(
        ExtensionApiVersion hostVersion,
        ExtensionApiVersion minApiVersion,
        ExtensionApiVersion? maxApiVersion = null)
    {
        if (maxApiVersion.HasValue && minApiVersion > maxApiVersion.Value)
        {
            return false;
        }

        if (hostVersion.Major != minApiVersion.Major)
        {
            return false;
        }

        if (hostVersion < minApiVersion)
        {
            return false;
        }

        if (maxApiVersion.HasValue && hostVersion > maxApiVersion.Value)
        {
            return false;
        }

        return true;
    }
}

/// <summary>
/// Explicit, reference-counted buffer ownership lease that prevents premature disposal,
/// use-after-free, and pooled buffer leaks across host and extension boundaries.
/// </summary>
public sealed class OwnedBufferLease : IDisposable
{
    private sealed class SharedState
    {
        private readonly byte[] _buffer;
        private readonly int _offset;
        private readonly int _length;
        private readonly Action? _onRelease;
        private int _refCount;

        public SharedState(byte[] buffer, int offset, int length, Action? onRelease)
        {
            _buffer = buffer;
            _offset = offset;
            _length = length;
            _onRelease = onRelease;
            _refCount = 1;
        }

        public int ReferenceCount => Volatile.Read(ref _refCount);

        public ReadOnlyMemory<byte> Memory => new(_buffer, _offset, _length);

        public ReadOnlySpan<byte> Span => _buffer.AsSpan(_offset, _length);

        public int Length => _length;

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void ReleaseRef()
        {
            int remaining = Interlocked.Decrement(ref _refCount);
            if (remaining == 0)
            {
                _onRelease?.Invoke();
            }
        }
    }

    private readonly SharedState _state;
    private int _handleDisposed;

    private OwnedBufferLease(SharedState state)
    {
        _state = state;
    }

    /// <summary>
    /// True when this lease handle has been disposed.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _handleDisposed) != 0;

    /// <summary>
    /// Current active reference count on the underlying buffer.
    /// </summary>
    public int ReferenceCount => _state.ReferenceCount;

    /// <summary>
    /// Byte length of the leased view.
    /// </summary>
    public int Length
    {
        get
        {
            ThrowIfDisposed();
            return _state.Length;
        }
    }

    /// <summary>
    /// Read-only memory view of the leased buffer. Throws <see cref="ObjectDisposedException"/> if disposed.
    /// </summary>
    public ReadOnlyMemory<byte> Memory
    {
        get
        {
            ThrowIfDisposed();
            return _state.Memory;
        }
    }

    /// <summary>
    /// Read-only span view of the leased buffer. Throws <see cref="ObjectDisposedException"/> if disposed.
    /// </summary>
    public ReadOnlySpan<byte> Span
    {
        get
        {
            ThrowIfDisposed();
            return _state.Span;
        }
    }

    /// <summary>
    /// Creates an empty, non-pooled lease.
    /// </summary>
    public static OwnedBufferLease Empty()
    {
        return new OwnedBufferLease(new SharedState(Array.Empty<byte>(), 0, 0, onRelease: null));
    }

    /// <summary>
    /// Wraps an existing byte array segment with an optional release callback invoked once when the last reference disposes.
    /// </summary>
    public static OwnedBufferLease Wrap(byte[] buffer, int offset = 0, int? length = null, Action? onRelease = null)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int actualLength = length ?? (buffer.Length - offset);
        if (offset < 0 || actualLength < 0 || offset > buffer.Length - actualLength)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Buffer slice is out of range.");
        }

        return new OwnedBufferLease(new SharedState(buffer, offset, actualLength, onRelease));
    }

    /// <summary>
    /// Copies the supplied span into a pooled buffer backed by <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public static OwnedBufferLease CopyFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length == 0)
        {
            return Empty();
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(source.Length);
        source.CopyTo(rented);
        return new OwnedBufferLease(new SharedState(
            rented,
            0,
            source.Length,
            () => ArrayPool<byte>.Shared.Return(rented, clearArray: false)));
    }

    /// <summary>
    /// Acquires an independent reference-counted lease handle sharing the same underlying buffer.
    /// Each acquired handle must be disposed once by its owner.
    /// </summary>
    public OwnedBufferLease AcquireReference()
    {
        ThrowIfDisposed();
        if (!_state.TryAddRef())
        {
            throw new ObjectDisposedException(nameof(OwnedBufferLease));
        }

        return new OwnedBufferLease(_state);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _handleDisposed, 1) == 0)
        {
            _state.ReleaseRef();
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _handleDisposed) != 0, this);
    }
}

/// <summary>
/// Explicit stream ownership lease with a <see cref="LeaveOpen"/> guard that prevents
/// extensions from prematurely disposing caller-owned streams or leaking owned streams.
/// </summary>
public sealed class OwnedStreamLease : IDisposable
{
    private readonly Stream _stream;
    private int _disposed;

    public OwnedStreamLease(Stream stream, bool leaveOpen)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        LeaveOpen = leaveOpen;
    }

    /// <summary>
    /// When true, disposing this lease does not dispose the underlying stream.
    /// </summary>
    public bool LeaveOpen { get; }

    /// <summary>
    /// True after this lease has been disposed.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Returns the leased stream. Throws <see cref="ObjectDisposedException"/> if this lease has been disposed.
    /// </summary>
    public Stream Stream
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _stream;
        }
    }

    /// <summary>
    /// Reads the remaining stream bytes into an <see cref="OwnedBufferLease"/>.
    /// When <paramref name="maxBytes"/> is positive, enforces it as an explicit caller budget;
    /// when 0, no artificial upper cap is imposed.
    /// </summary>
    public async ValueTask<OwnedBufferLease> ReadToOwnedBufferAsync(long maxBytes = 0, CancellationToken cancellationToken = default)
    {
        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Maximum byte budget cannot be negative.");
        }

        Stream stream = Stream;
        using var ms = new MemoryStream();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long totalRead = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
                if (maxBytes > 0 && totalRead > maxBytes)
                {
                    throw new InvalidOperationException($"Stream content exceeded resource budget of {maxBytes} bytes.");
                }

                ms.Write(chunk, 0, read);
            }

            if (ms.TryGetBuffer(out ArraySegment<byte> segment))
            {
                return OwnedBufferLease.CopyFrom(segment.AsSpan());
            }

            return OwnedBufferLease.CopyFrom(ms.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk, clearArray: false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && !LeaveOpen)
        {
            _stream.Dispose();
        }
    }
}

/// <summary>
/// Severity level for extension diagnostics.
/// </summary>
public enum ExtensionDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Structured diagnostic message emitted by the extension host or an extension.
/// </summary>
public sealed record ExtensionDiagnostic(
    string Code,
    ExtensionDiagnosticSeverity Severity,
    string Message,
    string? SourceExtensionId = null,
    string? Detail = null);

/// <summary>
/// Thread-safe sink collecting diagnostics during extension discovery and execution.
/// </summary>
public sealed class ExtensionDiagnosticSink
{
    private readonly object _sync = new();
    private readonly List<ExtensionDiagnostic> _items = new();
    private readonly int _maxEntries;

    /// <summary>
    /// Creates a diagnostic sink. A value of 0 means unbounded; a positive value enforces an explicit caller cap.
    /// </summary>
    public ExtensionDiagnosticSink(int maxEntries = 0)
    {
        if (maxEntries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum entries cannot be negative.");
        }

        _maxEntries = maxEntries;
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _items.Count;
            }
        }
    }

    public bool HasErrors
    {
        get
        {
            lock (_sync)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].Severity == ExtensionDiagnosticSeverity.Error)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    public void Add(ExtensionDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        lock (_sync)
        {
            if (_maxEntries == 0 || _items.Count < _maxEntries)
            {
                _items.Add(diagnostic);
            }
        }
    }

    public void Info(string code, string message, string? sourceExtensionId = null, string? detail = null)
        => Add(new ExtensionDiagnostic(code, ExtensionDiagnosticSeverity.Info, message, sourceExtensionId, detail));

    public void Warn(string code, string message, string? sourceExtensionId = null, string? detail = null)
        => Add(new ExtensionDiagnostic(code, ExtensionDiagnosticSeverity.Warning, message, sourceExtensionId, detail));

    public void Error(string code, string message, string? sourceExtensionId = null, string? detail = null)
        => Add(new ExtensionDiagnostic(code, ExtensionDiagnosticSeverity.Error, message, sourceExtensionId, detail));

    public IReadOnlyList<ExtensionDiagnostic> Snapshot()
    {
        lock (_sync)
        {
            return _items.ToArray();
        }
    }
}

/// <summary>
/// Immutable progress report emitted by extension operations.
/// </summary>
public readonly record struct ExtensionProgress(int Completed, int Total, string Stage, string? Detail = null)
{
    public double Percent => Total > 0 ? Math.Clamp((double)Math.Max(0, Completed) / Total * 100.0, 0.0, 100.0) : 0.0;
}

/// <summary>
/// Resource budget applied to extension operations.
/// Wall-clock timeout defaults to 30 seconds; size and file budgets default to 0 (unbounded)
/// and are enforced whenever explicitly configured by the caller.
/// </summary>
public sealed record ExtensionResourceBudget
{
    public static ExtensionResourceBudget Default { get; } = new();

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public long MaxMemoryBytes { get; init; } = 0;
    public long MaxOutputBytes { get; init; } = 0;
    public int MaxOpenFiles { get; init; } = 0;
    public string? ScopedOutputRoot { get; init; }
}

/// <summary>
/// Shared execution context passed to all extension operations.
/// </summary>
public sealed class ExtensionOperationContext
{
    public ExtensionOperationContext(
        CancellationToken cancellationToken = default,
        IProgress<ExtensionProgress>? progress = null,
        ExtensionResourceBudget? budget = null,
        ExtensionDiagnosticSink? diagnostics = null,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        CancellationToken = cancellationToken;
        Progress = progress;
        Budget = budget ?? ExtensionResourceBudget.Default;
        Diagnostics = diagnostics ?? new ExtensionDiagnosticSink();
        Parameters = parameters ?? EmptyParameters;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyParameters =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public CancellationToken CancellationToken { get; }
    public IProgress<ExtensionProgress>? Progress { get; }
    public ExtensionResourceBudget Budget { get; }
    public ExtensionDiagnosticSink Diagnostics { get; }
    public IReadOnlyDictionary<string, string> Parameters { get; }

    public void ThrowIfCancellationRequested() => CancellationToken.ThrowIfCancellationRequested();

    public void ReportProgress(int completed, int total, string stage, string? detail = null)
    {
        Progress?.Report(new ExtensionProgress(completed, total, stage, detail));
    }
}

/// <summary>
/// Outcome status of an extension operation.
/// </summary>
public enum ExtensionOperationStatus
{
    Succeeded = 0,
    SucceededWithWarnings = 1,
    Unsupported = 2,
    Cancelled = 3,
    TimedOut = 4,
    Failed = 5,
    Faulted = 6
}

/// <summary>
/// Standardized result envelope returned by extension operations.
/// </summary>
public sealed class ExtensionResult<T>
{
    public ExtensionOperationStatus Status { get; }
    public T? Value { get; }
    public IReadOnlyList<ExtensionDiagnostic> Diagnostics { get; }
    public IReadOnlyList<string> Warnings { get; }
    public string? ErrorMessage { get; }

    public bool IsSuccess => Status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings;

    private ExtensionResult(
        ExtensionOperationStatus status,
        T? value,
        IReadOnlyList<ExtensionDiagnostic>? diagnostics,
        IReadOnlyList<string>? warnings,
        string? errorMessage)
    {
        Status = status;
        Value = value;
        Diagnostics = diagnostics ?? Array.Empty<ExtensionDiagnostic>();
        Warnings = warnings ?? Array.Empty<string>();
        ErrorMessage = errorMessage;
    }

    public static ExtensionResult<T> Success(
        T value,
        IReadOnlyList<ExtensionDiagnostic>? diagnostics = null,
        IReadOnlyList<string>? warnings = null)
    {
        bool hasWarnings = warnings is { Count: > 0 };
        if (!hasWarnings && diagnostics is not null)
        {
            for (int i = 0; i < diagnostics.Count; i++)
            {
                if (diagnostics[i].Severity == ExtensionDiagnosticSeverity.Warning)
                {
                    hasWarnings = true;
                    break;
                }
            }
        }

        return new ExtensionResult<T>(
            hasWarnings ? ExtensionOperationStatus.SucceededWithWarnings : ExtensionOperationStatus.Succeeded,
            value,
            diagnostics,
            warnings,
            errorMessage: null);
    }

    public static ExtensionResult<T> Unsupported(string reason, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Unsupported, default, diagnostics, null, reason);

    public static ExtensionResult<T> Cancelled(IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Cancelled, default, diagnostics, null, "Operation was cancelled.");

    public static ExtensionResult<T> TimedOut(string reason, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.TimedOut, default, diagnostics, null, reason);

    public static ExtensionResult<T> Failure(string errorMessage, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Failed, default, diagnostics, null, errorMessage);

    public static ExtensionResult<T> Faulted(string errorMessage, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Faulted, default, diagnostics, null, errorMessage);
}

/// <summary>
/// Categories of capabilities an extension may advertise.
/// </summary>
public enum ExtensionCapabilityKind
{
    ContainerReader = 0,
    VariantAdapter = 1,
    AssetDecoder = 2,
    AssetExporter = 3,
    AssetPreviewer = 4,
    MaterialInterpreter = 5,
    AssetEditor = 6,
    Analyzer = 7,
    Codec = 8
}

/// <summary>
/// Immutable descriptor advertising a single capability supported by an extension.
/// </summary>
public sealed record ExtensionCapabilityDescriptor(
    ExtensionCapabilityKind CapabilityKind,
    IReadOnlyList<string> FormatIds,
    IReadOnlyList<string> SupportedExtensions,
    int Priority,
    ExtensionApiVersion ApiVersion,
    bool IsReadOnly,
    string? Description = null);

/// <summary>
/// Root public contract implemented by every AssetStudio extension.
/// </summary>
public interface IAssetStudioExtension : IDisposable
{
    string Id { get; }
    string Name { get; }
    ExtensionApiVersion Version { get; }
    ExtensionApiVersion TargetApiVersion { get; }
    IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; }

    ValueTask InitializeAsync(ExtensionOperationContext context);
}

/// <summary>
/// Public asset metadata descriptor decoupled from internal engine object graphs.
/// </summary>
public sealed record ExtensionAssetDescriptor(
    string AssetId,
    string Name,
    string AssetKind,
    string FormatId,
    long ByteLength,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Entry discovered inside a custom container archive.
/// </summary>
public sealed record ExtensionContainerEntry(
    string RelativePath,
    long Offset,
    long Length,
    string? FormatId = null);

/// <summary>
/// Result payload returned by <see cref="IExtensionContainerReader"/>.
/// </summary>
public sealed record ExtensionContainerContents(
    string ContainerFormatId,
    IReadOnlyList<ExtensionContainerEntry> Entries);

/// <summary>
/// Request payload passed to <see cref="IExtensionCodec"/> for block or stream compression/decompression.
/// Caller retains ownership of <see cref="InputPayload"/>.
/// </summary>
public sealed record ExtensionCodecRequest(
    string CodecId,
    int? NumericCodecId,
    OwnedBufferLease InputPayload,
    long ExpectedOutputLength = -1,
    IReadOnlyDictionary<string, string>? Parameters = null);

/// <summary>
/// Result payload returned by <see cref="IExtensionCodec"/>.
/// Caller owns <see cref="OutputPayload"/> and must dispose this result when finished.
/// </summary>
public sealed class ExtensionCodecResult : IDisposable
{
    public ExtensionCodecResult(
        string codecId,
        OwnedBufferLease outputPayload,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        CodecId = codecId ?? throw new ArgumentNullException(nameof(codecId));
        OutputPayload = outputPayload ?? throw new ArgumentNullException(nameof(outputPayload));
        Metadata = metadata ?? EmptyMetadata;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyMetadata =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public string CodecId { get; }
    public OwnedBufferLease OutputPayload { get; }
    public IReadOnlyDictionary<string, string> Metadata { get; }

    public void Dispose() => OutputPayload.Dispose();
}

/// <summary>
/// Result payload returned by <see cref="IExtensionVariantAdapter"/>.
/// </summary>
public sealed class ExtensionVariantAdaptation : IDisposable
{
    public ExtensionVariantAdaptation(string normalizedFormatId, OwnedBufferLease adaptedPayload)
    {
        NormalizedFormatId = normalizedFormatId ?? throw new ArgumentNullException(nameof(normalizedFormatId));
        AdaptedPayload = adaptedPayload ?? throw new ArgumentNullException(nameof(adaptedPayload));
    }

    public string NormalizedFormatId { get; }
    public OwnedBufferLease AdaptedPayload { get; }

    public void Dispose() => AdaptedPayload.Dispose();
}

/// <summary>
/// Result payload returned by <see cref="IExtensionAssetDecoder"/>.
/// </summary>
public sealed class ExtensionDecodedAsset : IDisposable
{
    public ExtensionDecodedAsset(
        string decodedFormatId,
        OwnedBufferLease decodedPayload,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        DecodedFormatId = decodedFormatId ?? throw new ArgumentNullException(nameof(decodedFormatId));
        DecodedPayload = decodedPayload ?? throw new ArgumentNullException(nameof(decodedPayload));
        Attributes = attributes ?? EmptyAttributes;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyAttributes =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public string DecodedFormatId { get; }
    public OwnedBufferLease DecodedPayload { get; }
    public IReadOnlyDictionary<string, string> Attributes { get; }

    public void Dispose() => DecodedPayload.Dispose();
}

/// <summary>
/// Export request passed to <see cref="IExtensionAssetExporter"/>.
/// Caller retains ownership of <see cref="SourcePayload"/> unless explicitly transferred.
/// </summary>
public sealed record ExtensionExportRequest(
    ExtensionAssetDescriptor Asset,
    string TargetFormatId,
    OwnedBufferLease SourcePayload,
    string SuggestedFileName);

/// <summary>
/// Export artifact returned by <see cref="IExtensionAssetExporter"/>.
/// Caller owns <see cref="Content"/> and must dispose this artifact when done.
/// </summary>
public sealed class ExtensionExportArtifact : IDisposable
{
    public ExtensionExportArtifact(string relativeFileName, string mimeType, OwnedBufferLease content)
    {
        RelativeFileName = relativeFileName ?? throw new ArgumentNullException(nameof(relativeFileName));
        MimeType = mimeType ?? throw new ArgumentNullException(nameof(mimeType));
        Content = content ?? throw new ArgumentNullException(nameof(content));
    }

    public string RelativeFileName { get; }
    public string MimeType { get; }
    public OwnedBufferLease Content { get; }

    public void Dispose() => Content.Dispose();
}

/// <summary>
/// Preview frame returned by <see cref="IExtensionAssetPreviewer"/> (e.g., RGBA8 pixel buffer or UTF-8 text preview).
/// </summary>
public sealed class ExtensionPreviewFrame : IDisposable
{
    public ExtensionPreviewFrame(string mediaType, int width, int height, OwnedBufferLease payload)
    {
        MediaType = mediaType ?? throw new ArgumentNullException(nameof(mediaType));
        Width = width;
        Height = height;
        Payload = payload ?? throw new ArgumentNullException(nameof(payload));
    }

    public string MediaType { get; }
    public int Width { get; }
    public int Height { get; }
    public OwnedBufferLease Payload { get; }

    public void Dispose() => Payload.Dispose();
}

/// <summary>
/// Public material description input passed to <see cref="IExtensionMaterialInterpreter"/>.
/// </summary>
public sealed record ExtensionMaterialInput(
    string MaterialName,
    string ShaderName,
    IReadOnlyDictionary<string, float> FloatProperties,
    IReadOnlyDictionary<string, string> TextureSlots);

/// <summary>
/// Normalized PBR-oriented material interpretation returned by <see cref="IExtensionMaterialInterpreter"/>.
/// </summary>
public sealed record ExtensionMaterialDescription(
    string ShadingModel,
    IReadOnlyDictionary<string, float> ResolvedScalars,
    IReadOnlyDictionary<string, string> ResolvedTextureBindings);

/// <summary>
/// Request passed to <see cref="IExtensionAssetEditor"/>.
/// </summary>
public sealed record ExtensionEditRequest(
    ExtensionAssetDescriptor Asset,
    string OperationKind,
    OwnedBufferLease SourcePayload,
    IReadOnlyDictionary<string, string>? Arguments = null);

/// <summary>
/// Result returned by <see cref="IExtensionAssetEditor"/>.
/// </summary>
public sealed class ExtensionEditResult : IDisposable
{
    public ExtensionEditResult(OwnedBufferLease modifiedPayload, string summary)
    {
        ModifiedPayload = modifiedPayload ?? throw new ArgumentNullException(nameof(modifiedPayload));
        Summary = summary ?? string.Empty;
    }

    public OwnedBufferLease ModifiedPayload { get; }
    public string Summary { get; }

    public void Dispose() => ModifiedPayload.Dispose();
}

/// <summary>
/// Single finding emitted by <see cref="IExtensionAnalyzer"/>.
/// </summary>
public sealed record ExtensionAnalysisFinding(
    string RuleId,
    ExtensionDiagnosticSeverity Severity,
    string Message,
    IReadOnlyDictionary<string, string>? Properties = null);

/// <summary>
/// Structured analysis report returned by <see cref="IExtensionAnalyzer"/>.
/// </summary>
public sealed record ExtensionAnalysisReport(
    string AssetId,
    string Summary,
    IReadOnlyList<ExtensionAnalysisFinding> Findings);

/// <summary>
/// Extension contract for reading custom container formats.
/// </summary>
public interface IExtensionContainerReader : IAssetStudioExtension
{
    bool CanRead(ReadOnlySpan<byte> headerBytes, string fileName);
    ValueTask<ExtensionResult<ExtensionContainerContents>> ReadContainerAsync(
        OwnedStreamLease streamLease,
        string sourceName,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for block or stream compression/decompression codecs.
/// </summary>
public interface IExtensionCodec : IAssetStudioExtension
{
    bool CanHandleCodec(string codecId, int? numericCodecId, ReadOnlySpan<byte> headerBytes);
    bool SupportsCompression { get; }
    ValueTask<ExtensionResult<ExtensionCodecResult>> DecompressAsync(
        ExtensionCodecRequest request,
        ExtensionOperationContext context);
    ValueTask<ExtensionResult<ExtensionCodecResult>> CompressAsync(
        ExtensionCodecRequest request,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for adapting format variants before decoding.
/// </summary>
public interface IExtensionVariantAdapter : IAssetStudioExtension
{
    bool SupportsVariant(string formatId, string? engineVersion);
    ValueTask<ExtensionResult<ExtensionVariantAdaptation>> AdaptAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease rawPayload,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for decoding specialized asset payloads.
/// </summary>
public interface IExtensionAssetDecoder : IAssetStudioExtension
{
    bool CanDecode(ExtensionAssetDescriptor asset);
    ValueTask<ExtensionResult<ExtensionDecodedAsset>> DecodeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease encodedData,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for exporting assets to additional target formats.
/// </summary>
public interface IExtensionAssetExporter : IAssetStudioExtension
{
    bool CanExport(ExtensionAssetDescriptor asset, string targetFormatId);
    ValueTask<ExtensionResult<ExtensionExportArtifact>> ExportAsync(
        ExtensionExportRequest request,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for rendering custom asset previews.
/// </summary>
public interface IExtensionAssetPreviewer : IAssetStudioExtension
{
    bool CanPreview(ExtensionAssetDescriptor asset);
    ValueTask<ExtensionResult<ExtensionPreviewFrame>> RenderPreviewAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for interpreting custom shader/material definitions.
/// </summary>
public interface IExtensionMaterialInterpreter : IAssetStudioExtension
{
    bool CanInterpret(ExtensionMaterialInput material);
    ValueTask<ExtensionResult<ExtensionMaterialDescription>> InterpretMaterialAsync(
        ExtensionMaterialInput material,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for editing asset payloads.
/// </summary>
public interface IExtensionAssetEditor : IAssetStudioExtension
{
    bool CanEdit(ExtensionAssetDescriptor asset, string operationKind);
    ValueTask<ExtensionResult<ExtensionEditResult>> EditAsync(
        ExtensionEditRequest request,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for read-only asset inspection and diagnostics.
/// </summary>
public interface IExtensionAnalyzer : IAssetStudioExtension
{
    bool CanAnalyze(ExtensionAssetDescriptor asset);
    ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context);
}
