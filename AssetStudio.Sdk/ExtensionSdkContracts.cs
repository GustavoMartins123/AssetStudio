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

    /// <summary>
    /// Major semantic version component. Breaking contract changes increment this value.
    /// </summary>
    public int Major { get; }

    /// <summary>
    /// Minor semantic version component. Backward-compatible additions increment this value.
    /// </summary>
    public int Minor { get; }

    /// <summary>
    /// Patch semantic version component. Backward-compatible fixes increment this value.
    /// </summary>
    public int Patch { get; }

    /// <summary>
    /// Optional pre-release identifier (for example, <c>preview.1</c>).
    /// </summary>
    public string? PreRelease { get; }

    /// <summary>
    /// Initializes a semantic version value for SDK API negotiation or extension versioning.
    /// </summary>
    /// <param name="major">Non-negative major version number.</param>
    /// <param name="minor">Non-negative minor version number.</param>
    /// <param name="patch">Non-negative patch version number.</param>
    /// <param name="preRelease">Optional pre-release label containing ASCII letters, digits, '.', or '-'.</param>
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

    /// <summary>
    /// Compares this semantic version against <paramref name="other"/>.
    /// </summary>
    /// <param name="other">The semantic version to compare with.</param>
    /// <returns>A negative value if less than, zero if equal, or positive if greater than <paramref name="other"/>.</returns>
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

    /// <summary>Determines whether <paramref name="left"/> precedes <paramref name="right"/>.</summary>
    public static bool operator <(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) < 0;

    /// <summary>Determines whether <paramref name="left"/> precedes or equals <paramref name="right"/>.</summary>
    public static bool operator <=(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) <= 0;

    /// <summary>Determines whether <paramref name="left"/> follows <paramref name="right"/>.</summary>
    public static bool operator >(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) > 0;

    /// <summary>Determines whether <paramref name="left"/> follows or equals <paramref name="right"/>.</summary>
    public static bool operator >=(ExtensionApiVersion left, ExtensionApiVersion right) => left.CompareTo(right) >= 0;

    /// <summary>
    /// Formats this semantic version as <c>MAJOR.MINOR.PATCH[-prerelease]</c>.
    /// </summary>
    public override string ToString()
    {
        return PreRelease is null
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{PreRelease}";
    }

    /// <summary>
    /// Attempts to parse a semantic version string in <c>MAJOR.MINOR.PATCH[-prerelease]</c> format.
    /// </summary>
    /// <param name="text">Input text to parse.</param>
    /// <param name="version">Parsed version when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if parsing succeeded; otherwise <see langword="false"/>.</returns>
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

    /// <summary>
    /// Parses a semantic version string in <c>MAJOR.MINOR.PATCH[-prerelease]</c> format.
    /// </summary>
    /// <param name="text">Input text to parse.</param>
    /// <returns>The parsed <see cref="ExtensionApiVersion"/>.</returns>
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

    /// <summary>
    /// Releases this lease handle. When the final reference handle is disposed, the underlying release callback runs once.
    /// </summary>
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

    /// <summary>
    /// Initializes a stream lease wrapping <paramref name="stream"/>.
    /// </summary>
    /// <param name="stream">Underlying stream to lease.</param>
    /// <param name="leaveOpen">When <see langword="true"/>, disposing this lease leaves <paramref name="stream"/> open.</param>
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

    /// <summary>
    /// Disposes this lease handle and, when <see cref="LeaveOpen"/> is <see langword="false"/>, disposes the wrapped stream once.
    /// </summary>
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
    /// <summary>Informational diagnostic message.</summary>
    Info = 0,
    /// <summary>Non-fatal warning diagnostic message.</summary>
    Warning = 1,
    /// <summary>Error diagnostic message indicating failure or policy rejection.</summary>
    Error = 2
}

/// <summary>
/// Structured diagnostic message emitted by the extension host or an extension.
/// </summary>
/// <param name="Code">Stable machine-readable diagnostic identifier.</param>
/// <param name="Severity">Severity level of the diagnostic.</param>
/// <param name="Message">Human-readable diagnostic description.</param>
/// <param name="SourceExtensionId">Optional extension identifier that emitted or triggered the diagnostic.</param>
/// <param name="Detail">Optional extended diagnostic detail such as structured context or stack trace.</param>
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

    /// <summary>
    /// Number of diagnostics currently stored in the sink.
    /// </summary>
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

    /// <summary>
    /// Indicates whether at least one <see cref="ExtensionDiagnosticSeverity.Error"/> entry has been recorded.
    /// </summary>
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

    /// <summary>
    /// Appends a diagnostic entry to the sink.
    /// </summary>
    /// <param name="diagnostic">Diagnostic record to append.</param>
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

    /// <summary>
    /// Appends an informational diagnostic entry.
    /// </summary>
    public void Info(string code, string message, string? sourceExtensionId = null, string? detail = null)
        => Add(new ExtensionDiagnostic(code, ExtensionDiagnosticSeverity.Info, message, sourceExtensionId, detail));

    /// <summary>
    /// Appends a warning diagnostic entry.
    /// </summary>
    public void Warn(string code, string message, string? sourceExtensionId = null, string? detail = null)
        => Add(new ExtensionDiagnostic(code, ExtensionDiagnosticSeverity.Warning, message, sourceExtensionId, detail));

    /// <summary>
    /// Appends an error diagnostic entry.
    /// </summary>
    public void Error(string code, string message, string? sourceExtensionId = null, string? detail = null)
        => Add(new ExtensionDiagnostic(code, ExtensionDiagnosticSeverity.Error, message, sourceExtensionId, detail));

    /// <summary>
    /// Returns a point-in-time snapshot copy of recorded diagnostics.
    /// </summary>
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
/// <param name="Completed">Number of completed units of work.</param>
/// <param name="Total">Total expected units of work.</param>
/// <param name="Stage">Short stage label describing current activity.</param>
/// <param name="Detail">Optional item or step detail.</param>
public readonly record struct ExtensionProgress(int Completed, int Total, string Stage, string? Detail = null)
{
    /// <summary>
    /// Clamped completion percentage in the range <c>[0, 100]</c>.
    /// </summary>
    public double Percent => Total > 0 ? Math.Clamp((double)Math.Max(0, Completed) / Total * 100.0, 0.0, 100.0) : 0.0;
}

/// <summary>
/// Resource budget applied to extension operations.
/// Wall-clock timeout defaults to 30 seconds; size and file budgets default to 0 (unbounded)
/// and are enforced whenever explicitly configured by the caller.
/// </summary>
public sealed record ExtensionResourceBudget
{
    /// <summary>
    /// Default resource budget with a 30-second timeout and unbounded size/file limits.
    /// </summary>
    public static ExtensionResourceBudget Default { get; } = new();

    /// <summary>Wall-clock execution timeout.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Optional maximum memory budget in bytes (<c>0</c> means unbounded).</summary>
    public long MaxMemoryBytes { get; init; } = 0;

    /// <summary>Optional maximum output payload size in bytes (<c>0</c> means unbounded).</summary>
    public long MaxOutputBytes { get; init; } = 0;

    /// <summary>Optional maximum open file count (<c>0</c> means unbounded).</summary>
    public int MaxOpenFiles { get; init; } = 0;

    /// <summary>Optional root directory constraining extension file output writes.</summary>
    public string? ScopedOutputRoot { get; init; }
}

/// <summary>
/// Shared execution context passed to all extension operations.
/// </summary>
public sealed class ExtensionOperationContext
{
    /// <summary>
    /// Initializes an operation context for invoking an extension contract.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <param name="progress">Optional progress reporting sink.</param>
    /// <param name="budget">Optional resource budget; defaults to <see cref="ExtensionResourceBudget.Default"/>.</param>
    /// <param name="diagnostics">Optional diagnostic sink; a new sink is created when omitted.</param>
    /// <param name="parameters">Optional key-value operation parameters.</param>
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

    /// <summary>Cancellation token associated with this operation.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Optional progress receiver for stage updates.</summary>
    public IProgress<ExtensionProgress>? Progress { get; }

    /// <summary>Resource budget enforced for this operation.</summary>
    public ExtensionResourceBudget Budget { get; }

    /// <summary>Diagnostic sink collecting structured messages during execution.</summary>
    public ExtensionDiagnosticSink Diagnostics { get; }

    /// <summary>Read-only operation parameters supplied by the caller.</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; }

    /// <summary>Throws <see cref="OperationCanceledException"/> if cancellation has been requested.</summary>
    public void ThrowIfCancellationRequested() => CancellationToken.ThrowIfCancellationRequested();

    /// <summary>Reports progress to <see cref="Progress"/> when configured.</summary>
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
    /// <summary>Operation completed without warnings or errors.</summary>
    Succeeded = 0,
    /// <summary>Operation completed with one or more warnings.</summary>
    SucceededWithWarnings = 1,
    /// <summary>Input or format is not supported by the extension.</summary>
    Unsupported = 2,
    /// <summary>Operation was cancelled before completion.</summary>
    Cancelled = 3,
    /// <summary>Operation exceeded its timeout budget.</summary>
    TimedOut = 4,
    /// <summary>Operation failed cleanly with a domain or policy error.</summary>
    Failed = 5,
    /// <summary>Extension faulted due to an unhandled exception or worker crash.</summary>
    Faulted = 6
}

/// <summary>
/// Standardized result envelope returned by extension operations.
/// </summary>
/// <typeparam name="T">Payload type produced on success.</typeparam>
public sealed class ExtensionResult<T>
{
    /// <summary>Terminal status of the operation.</summary>
    public ExtensionOperationStatus Status { get; }

    /// <summary>Result payload when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T? Value { get; }

    /// <summary>Structured diagnostics associated with the operation.</summary>
    public IReadOnlyList<ExtensionDiagnostic> Diagnostics { get; }

    /// <summary>Human-readable warning messages associated with the operation.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Error description when the operation did not succeed.</summary>
    public string? ErrorMessage { get; }

    /// <summary>True when <see cref="Status"/> is <see cref="ExtensionOperationStatus.Succeeded"/> or <see cref="ExtensionOperationStatus.SucceededWithWarnings"/>.</summary>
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

    /// <summary>Creates a successful result envelope, automatically promoting status to <see cref="ExtensionOperationStatus.SucceededWithWarnings"/> when warnings are present.</summary>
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

    /// <summary>Creates an <see cref="ExtensionOperationStatus.Unsupported"/> result envelope.</summary>
    public static ExtensionResult<T> Unsupported(string reason, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Unsupported, default, diagnostics, null, reason);

    /// <summary>Creates a <see cref="ExtensionOperationStatus.Cancelled"/> result envelope.</summary>
    public static ExtensionResult<T> Cancelled(IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Cancelled, default, diagnostics, null, "Operation was cancelled.");

    /// <summary>Creates a <see cref="ExtensionOperationStatus.TimedOut"/> result envelope.</summary>
    public static ExtensionResult<T> TimedOut(string reason, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.TimedOut, default, diagnostics, null, reason);

    /// <summary>Creates a <see cref="ExtensionOperationStatus.Failed"/> result envelope.</summary>
    public static ExtensionResult<T> Failure(string errorMessage, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Failed, default, diagnostics, null, errorMessage);

    /// <summary>Creates a <see cref="ExtensionOperationStatus.Faulted"/> result envelope.</summary>
    public static ExtensionResult<T> Faulted(string errorMessage, IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
        => new(ExtensionOperationStatus.Faulted, default, diagnostics, null, errorMessage);
}

/// <summary>
/// Categories of capabilities an extension may advertise.
/// </summary>
public enum ExtensionCapabilityKind
{
    /// <summary>Reads entries from custom container or archive formats.</summary>
    ContainerReader = 0,
    /// <summary>Adapts format variants before asset decoding.</summary>
    VariantAdapter = 1,
    /// <summary>Decodes specialized asset payloads.</summary>
    AssetDecoder = 2,
    /// <summary>Exports assets into custom output formats.</summary>
    AssetExporter = 3,
    /// <summary>Renders custom asset previews.</summary>
    AssetPreviewer = 4,
    /// <summary>Interprets shader and material definitions into normalized PBR properties.</summary>
    MaterialInterpreter = 5,
    /// <summary>Performs controlled edits on asset payloads.</summary>
    AssetEditor = 6,
    /// <summary>Performs read-only inspection and emits structured findings.</summary>
    Analyzer = 7,
    /// <summary>Compresses or decompresses block or stream payloads.</summary>
    Codec = 8
}

/// <summary>
/// Immutable descriptor advertising a single capability supported by an extension.
/// </summary>
/// <param name="CapabilityKind">Category of capability provided.</param>
/// <param name="FormatIds">Format identifiers handled by this capability.</param>
/// <param name="SupportedExtensions">File extensions associated with this capability.</param>
/// <param name="Priority">Resolution priority used when multiple extensions support the same format.</param>
/// <param name="ApiVersion">SDK API version targeted by this capability.</param>
/// <param name="IsReadOnly">Whether this capability performs read-only operations.</param>
/// <param name="Description">Optional human-readable summary of the capability.</param>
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
    /// <summary>Unique lowercase extension identifier matching <see cref="ExtensionManifest.Id"/>.</summary>
    string Id { get; }

    /// <summary>Human-readable extension display name.</summary>
    string Name { get; }

    /// <summary>Semantic version of the extension implementation.</summary>
    ExtensionApiVersion Version { get; }

    /// <summary>Host SDK API version targeted by the extension.</summary>
    ExtensionApiVersion TargetApiVersion { get; }

    /// <summary>Capabilities advertised at runtime; must align with manifest declarations and implemented interfaces.</summary>
    IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; }

    /// <summary>Initializes the extension before capability methods are invoked.</summary>
    ValueTask InitializeAsync(ExtensionOperationContext context);
}

/// <summary>
/// Standard additive metadata keys populated on <see cref="ExtensionAssetDescriptor.Metadata"/>
/// when dispatching asset editors or analyzers with Unity container format and edit capability context.
/// </summary>
public static class ExtensionAssetMetadataKeys
{
    /// <summary>Unity engine version string reported by the source SerializedFile.</summary>
    public const string UnityVersion = "unityVersion";

    /// <summary>Numeric SerializedFile format version (for example, <c>17</c>, <c>22</c>, or <c>28</c>).</summary>
    public const string SerializedFormatVersion = "serializedFormatVersion";

    /// <summary>Container signature (for example, <c>UnityFS</c>, <c>UnityWeb</c>, <c>UnityRaw</c>, or <c>Standalone</c>).</summary>
    public const string ContainerSignature = "containerSignature";

    /// <summary>Byte order of the source SerializedFile (<c>LittleEndian</c> or <c>BigEndian</c>).</summary>
    public const string Endianness = "endianness";

    /// <summary>Centralized edit capability support level (<c>Supported</c>, <c>Experimental</c>, or <c>ReadOnly</c>).</summary>
    public const string EditSupportLevel = "editSupportLevel";
}

/// <summary>
/// Public asset metadata descriptor decoupled from internal engine object graphs.
/// </summary>
/// <param name="AssetId">Stable identifier for the asset within the caller's session.</param>
/// <param name="Name">Logical name of the asset.</param>
/// <param name="AssetKind">Asset category or class name (for example, <c>Texture2D</c> or <c>Binary</c>).</param>
/// <param name="FormatId">Format identifier used for capability matching.</param>
/// <param name="ByteLength">Payload byte length.</param>
/// <param name="Metadata">Optional string metadata associated with the asset.</param>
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
/// <param name="RelativePath">Normalized relative path of the entry inside the container.</param>
/// <param name="Offset">Byte offset of the entry payload within the container stream.</param>
/// <param name="Length">Byte length of the entry payload.</param>
/// <param name="FormatId">Optional format identifier for the entry payload.</param>
public sealed record ExtensionContainerEntry(
    string RelativePath,
    long Offset,
    long Length,
    string? FormatId = null);

/// <summary>
/// Result payload returned by <see cref="IExtensionContainerReader"/>.
/// </summary>
/// <param name="ContainerFormatId">Container format identifier recognized by the reader.</param>
/// <param name="Entries">Ordered entries discovered inside the container.</param>
public sealed record ExtensionContainerContents(
    string ContainerFormatId,
    IReadOnlyList<ExtensionContainerEntry> Entries);

/// <summary>
/// Request payload passed to <see cref="IExtensionCodec"/> for block or stream compression/decompression.
/// Caller retains ownership of <see cref="InputPayload"/>.
/// </summary>
/// <param name="CodecId">Logical codec format identifier.</param>
/// <param name="NumericCodecId">Optional numeric block codec identifier.</param>
/// <param name="InputPayload">Caller-owned input buffer lease.</param>
/// <param name="ExpectedOutputLength">Expected uncompressed byte length, or <c>-1</c> when unknown.</param>
/// <param name="Parameters">Optional codec parameters.</param>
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
    /// <summary>Initializes a codec result wrapping an owned output buffer lease.</summary>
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

    /// <summary>Codec identifier that produced the output payload.</summary>
    public string CodecId { get; }

    /// <summary>Owned output buffer lease containing compressed or decompressed bytes.</summary>
    public OwnedBufferLease OutputPayload { get; }

    /// <summary>Optional codec metadata returned alongside the output buffer.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>Disposes <see cref="OutputPayload"/>.</summary>
    public void Dispose() => OutputPayload.Dispose();
}

/// <summary>
/// Result payload returned by <see cref="IExtensionVariantAdapter"/>.
/// </summary>
public sealed class ExtensionVariantAdaptation : IDisposable
{
    /// <summary>Initializes a variant adaptation result wrapping an owned payload lease.</summary>
    public ExtensionVariantAdaptation(string normalizedFormatId, OwnedBufferLease adaptedPayload)
    {
        NormalizedFormatId = normalizedFormatId ?? throw new ArgumentNullException(nameof(normalizedFormatId));
        AdaptedPayload = adaptedPayload ?? throw new ArgumentNullException(nameof(adaptedPayload));
    }

    /// <summary>Normalized format identifier after adaptation.</summary>
    public string NormalizedFormatId { get; }

    /// <summary>Owned buffer lease containing the adapted payload.</summary>
    public OwnedBufferLease AdaptedPayload { get; }

    /// <summary>Disposes <see cref="AdaptedPayload"/>.</summary>
    public void Dispose() => AdaptedPayload.Dispose();
}

/// <summary>
/// Result payload returned by <see cref="IExtensionAssetDecoder"/>.
/// </summary>
public sealed class ExtensionDecodedAsset : IDisposable
{
    /// <summary>Initializes a decoded asset result wrapping an owned payload lease.</summary>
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

    /// <summary>Format identifier describing the decoded payload representation.</summary>
    public string DecodedFormatId { get; }

    /// <summary>Owned buffer lease containing decoded bytes.</summary>
    public OwnedBufferLease DecodedPayload { get; }

    /// <summary>Optional key-value attributes extracted during decoding.</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; }

    /// <summary>Disposes <see cref="DecodedPayload"/>.</summary>
    public void Dispose() => DecodedPayload.Dispose();
}

/// <summary>
/// Export request passed to <see cref="IExtensionAssetExporter"/>.
/// Caller retains ownership of <see cref="SourcePayload"/> unless explicitly transferred.
/// </summary>
/// <param name="Asset">Descriptor of the source asset.</param>
/// <param name="TargetFormatId">Requested export format identifier.</param>
/// <param name="SourcePayload">Caller-owned source payload lease.</param>
/// <param name="SuggestedFileName">Suggested base file name for the exported artifact.</param>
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
    /// <summary>Initializes an export artifact wrapping an owned content buffer lease.</summary>
    public ExtensionExportArtifact(string relativeFileName, string mimeType, OwnedBufferLease content)
    {
        RelativeFileName = relativeFileName ?? throw new ArgumentNullException(nameof(relativeFileName));
        MimeType = mimeType ?? throw new ArgumentNullException(nameof(mimeType));
        Content = content ?? throw new ArgumentNullException(nameof(content));
    }

    /// <summary>Safe relative file path for writing the exported artifact within a scoped output root.</summary>
    public string RelativeFileName { get; }

    /// <summary>MIME media type of the exported artifact.</summary>
    public string MimeType { get; }

    /// <summary>Owned buffer lease containing the serialized artifact bytes.</summary>
    public OwnedBufferLease Content { get; }

    /// <summary>Disposes <see cref="Content"/>.</summary>
    public void Dispose() => Content.Dispose();
}

/// <summary>
/// Preview frame returned by <see cref="IExtensionAssetPreviewer"/> (e.g., RGBA8 pixel buffer or UTF-8 text preview).
/// </summary>
public sealed class ExtensionPreviewFrame : IDisposable
{
    /// <summary>Initializes a preview frame wrapping an owned payload lease.</summary>
    public ExtensionPreviewFrame(string mediaType, int width, int height, OwnedBufferLease payload)
    {
        MediaType = mediaType ?? throw new ArgumentNullException(nameof(mediaType));
        Width = width;
        Height = height;
        Payload = payload ?? throw new ArgumentNullException(nameof(payload));
    }

    /// <summary>Media type of the preview payload (for example, <c>image/rgba8</c> or <c>text/plain</c>).</summary>
    public string MediaType { get; }

    /// <summary>Image width in pixels, or <c>0</c> for non-image previews.</summary>
    public int Width { get; }

    /// <summary>Image height in pixels, or <c>0</c> for non-image previews.</summary>
    public int Height { get; }

    /// <summary>Owned buffer lease containing the preview data.</summary>
    public OwnedBufferLease Payload { get; }

    /// <summary>Disposes <see cref="Payload"/>.</summary>
    public void Dispose() => Payload.Dispose();
}

/// <summary>
/// Public material description input passed to <see cref="IExtensionMaterialInterpreter"/>.
/// </summary>
/// <param name="MaterialName">Name of the material asset.</param>
/// <param name="ShaderName">Name of the shader used by the material.</param>
/// <param name="FloatProperties">Scalar material properties keyed by shader property name.</param>
/// <param name="TextureSlots">Texture slot bindings keyed by shader property name.</param>
public sealed record ExtensionMaterialInput(
    string MaterialName,
    string ShaderName,
    IReadOnlyDictionary<string, float> FloatProperties,
    IReadOnlyDictionary<string, string> TextureSlots);

/// <summary>
/// Normalized PBR-oriented material interpretation returned by <see cref="IExtensionMaterialInterpreter"/>.
/// </summary>
/// <param name="ShadingModel">Normalized shading model identifier (for example, <c>PBR_MetallicRoughness</c>).</param>
/// <param name="ResolvedScalars">Normalized scalar material parameters.</param>
/// <param name="ResolvedTextureBindings">Normalized texture bindings keyed by standard PBR channel name.</param>
public sealed record ExtensionMaterialDescription(
    string ShadingModel,
    IReadOnlyDictionary<string, float> ResolvedScalars,
    IReadOnlyDictionary<string, string> ResolvedTextureBindings);

/// <summary>
/// Request passed to <see cref="IExtensionAssetEditor"/>.
/// </summary>
/// <param name="Asset">Descriptor of the asset to edit.</param>
/// <param name="OperationKind">Logical edit operation name.</param>
/// <param name="SourcePayload">Caller-owned source payload lease.</param>
/// <param name="Arguments">Optional edit operation arguments.</param>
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
    /// <summary>Initializes an edit result wrapping an owned modified payload lease.</summary>
    public ExtensionEditResult(OwnedBufferLease modifiedPayload, string summary)
    {
        ModifiedPayload = modifiedPayload ?? throw new ArgumentNullException(nameof(modifiedPayload));
        Summary = summary ?? string.Empty;
    }

    /// <summary>Owned buffer lease containing the modified asset bytes.</summary>
    public OwnedBufferLease ModifiedPayload { get; }

    /// <summary>Human-readable summary of changes applied.</summary>
    public string Summary { get; }

    /// <summary>Disposes <see cref="ModifiedPayload"/>.</summary>
    public void Dispose() => ModifiedPayload.Dispose();
}

/// <summary>
/// Single finding emitted by <see cref="IExtensionAnalyzer"/>.
/// </summary>
/// <param name="RuleId">Stable rule or diagnostic identifier for the finding.</param>
/// <param name="Severity">Severity level of the finding.</param>
/// <param name="Message">Human-readable finding message.</param>
/// <param name="Properties">Optional structured key-value properties attached to the finding.</param>
public sealed record ExtensionAnalysisFinding(
    string RuleId,
    ExtensionDiagnosticSeverity Severity,
    string Message,
    IReadOnlyDictionary<string, string>? Properties = null);

/// <summary>
/// Structured analysis report returned by <see cref="IExtensionAnalyzer"/>.
/// </summary>
/// <param name="AssetId">Identifier of the analyzed asset.</param>
/// <param name="Summary">Human-readable summary of the analysis.</param>
/// <param name="Findings">Ordered findings emitted during analysis.</param>
public sealed record ExtensionAnalysisReport(
    string AssetId,
    string Summary,
    IReadOnlyList<ExtensionAnalysisFinding> Findings);

/// <summary>
/// Extension contract for reading custom container formats.
/// </summary>
public interface IExtensionContainerReader : IAssetStudioExtension
{
    /// <summary>Returns <see langword="true"/> when the header bytes or file name match a container format handled by this reader.</summary>
    bool CanRead(ReadOnlySpan<byte> headerBytes, string fileName);

    /// <summary>Parses container entries from a caller-owned <see cref="OwnedStreamLease"/> without disposing caller-owned streams.</summary>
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
    /// <summary>Returns <see langword="true"/> when this codec handles the given codec identifier or header signature.</summary>
    bool CanHandleCodec(string codecId, int? numericCodecId, ReadOnlySpan<byte> headerBytes);

    /// <summary>Indicates whether <see cref="CompressAsync"/> is implemented in addition to <see cref="DecompressAsync"/>.</summary>
    bool SupportsCompression { get; }

    /// <summary>Decompresses the caller-owned input payload and returns an owned output buffer lease.</summary>
    ValueTask<ExtensionResult<ExtensionCodecResult>> DecompressAsync(
        ExtensionCodecRequest request,
        ExtensionOperationContext context);

    /// <summary>Compresses the caller-owned input payload and returns an owned output buffer lease.</summary>
    ValueTask<ExtensionResult<ExtensionCodecResult>> CompressAsync(
        ExtensionCodecRequest request,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for adapting format variants before decoding.
/// </summary>
public interface IExtensionVariantAdapter : IAssetStudioExtension
{
    /// <summary>Returns <see langword="true"/> when this adapter handles the specified format and engine version.</summary>
    bool SupportsVariant(string formatId, string? engineVersion);

    /// <summary>Normalizes a raw variant payload into a canonical representation.</summary>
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
    /// <summary>Returns <see langword="true"/> when this decoder supports the described asset.</summary>
    bool CanDecode(ExtensionAssetDescriptor asset);

    /// <summary>Decodes the caller-owned encoded asset payload.</summary>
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
    /// <summary>Returns <see langword="true"/> when this exporter can export <paramref name="asset"/> to <paramref name="targetFormatId"/>.</summary>
    bool CanExport(ExtensionAssetDescriptor asset, string targetFormatId);

    /// <summary>Exports an asset payload into an owned <see cref="ExtensionExportArtifact"/>.</summary>
    ValueTask<ExtensionResult<ExtensionExportArtifact>> ExportAsync(
        ExtensionExportRequest request,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for rendering custom asset previews.
/// </summary>
public interface IExtensionAssetPreviewer : IAssetStudioExtension
{
    /// <summary>Returns <see langword="true"/> when this previewer can render the described asset.</summary>
    bool CanPreview(ExtensionAssetDescriptor asset);

    /// <summary>Renders a preview frame from the caller-owned asset payload.</summary>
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
    /// <summary>Returns <see langword="true"/> when this interpreter recognizes the material shader.</summary>
    bool CanInterpret(ExtensionMaterialInput material);

    /// <summary>Produces a normalized PBR material description from raw material properties.</summary>
    ValueTask<ExtensionResult<ExtensionMaterialDescription>> InterpretMaterialAsync(
        ExtensionMaterialInput material,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for editing asset payloads.
/// </summary>
public interface IExtensionAssetEditor : IAssetStudioExtension
{
    /// <summary>Returns <see langword="true"/> when this editor supports <paramref name="operationKind"/> for <paramref name="asset"/>.</summary>
    bool CanEdit(ExtensionAssetDescriptor asset, string operationKind);

    /// <summary>Applies an edit operation to a caller-owned asset payload and returns an owned modified payload.</summary>
    ValueTask<ExtensionResult<ExtensionEditResult>> EditAsync(
        ExtensionEditRequest request,
        ExtensionOperationContext context);
}

/// <summary>
/// Extension contract for read-only asset inspection and diagnostics.
/// </summary>
public interface IExtensionAnalyzer : IAssetStudioExtension
{
    /// <summary>Returns <see langword="true"/> when this analyzer can inspect the described asset.</summary>
    bool CanAnalyze(ExtensionAssetDescriptor asset);

    /// <summary>Inspects the caller-owned asset payload and returns a structured analysis report.</summary>
    ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context);
}
