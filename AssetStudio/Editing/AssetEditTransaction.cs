#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Editing;

/// <summary>
/// Terminal outcome of an <see cref="AssetEditTransaction"/> execution.
/// </summary>
public enum TransactionStatus
{
    Committed,
    ConcurrentModificationBlocked,
    VerificationFailed,
    ValidationFailed,
    RolledBack,
    RecoveryRequired,
    Canceled
}

/// <summary>
/// Durable lifecycle state persisted in the write-ahead transaction journal.
/// </summary>
public enum TransactionJournalState
{
    Preparing,
    Staged,
    BackupsCreated,
    Applying,
    Verifying,
    Committed,
    RollingBack,
    RolledBack,
    RecoveryRequired
}

/// <summary>
/// Per-file execution state recorded in the transaction journal.
/// </summary>
public enum TransactionFileStepState
{
    Pending,
    Staged,
    BackedUp,
    Replaced,
    Restored,
    Failed
}

/// <summary>
/// Controls backup creation and post-commit backup retention.
/// </summary>
public enum TransactionBackupMode
{
    /// <summary>
    /// Creates verified backups before touching any target file and retains them after commit
    /// subject to the configured retention policy.
    /// </summary>
    Required,

    /// <summary>
    /// Creates verified backups before touching existing target files and retains them after commit
    /// subject to the configured retention policy.
    /// </summary>
    Optional,

    /// <summary>
    /// Explicit opt-in mode that does not retain persistent backups after commit.
    /// Transient rollback snapshots are still created before replacing live files and removed
    /// only after the committed journal state is durably flushed to disk.
    /// </summary>
    Disabled
}

/// <summary>
/// Deterministic failure-injection points exposed for transaction fault testing.
/// </summary>
public enum TransactionFaultStage
{
    BeforeStageWrite,
    AfterStageWrite,
    AfterVerification,
    AfterBackupCreated,
    BeforeReplaceFile,
    AfterReplaceFile,
    BeforePostApplyVerification,
    BeforeJournalCommitWrite,
    DuringRollback
}

/// <summary>
/// Context passed to <see cref="ITransactionFaultInjector.OnStage"/>.
/// </summary>
public sealed record TransactionFaultContext(
    string TransactionId,
    TransactionFaultStage Stage,
    int OperationIndex,
    string? TargetPath,
    string? AuxiliaryPath = null);

/// <summary>
/// Deterministic fault-injection seam invoked at each durable transaction boundary.
/// </summary>
public interface ITransactionFaultInjector
{
    void OnStage(TransactionFaultContext context);
}

/// <summary>
/// Delegate-backed implementation of <see cref="ITransactionFaultInjector"/>.
/// </summary>
public sealed class DelegateTransactionFaultInjector : ITransactionFaultInjector
{
    private readonly Action<TransactionFaultContext> _callback;

    public DelegateTransactionFaultInjector(Action<TransactionFaultContext> callback)
    {
        _callback = callback ?? throw new ArgumentNullException(nameof(callback));
    }

    public void OnStage(TransactionFaultContext context) => _callback(context);
}

/// <summary>
/// Cryptographic and filesystem metadata snapshot of a file on disk.
/// </summary>
public sealed record FileFingerprint(
    string FullPath,
    bool Exists,
    string? Sha256,
    long Length,
    DateTimeOffset? LastWriteTimeUtc);

/// <summary>
/// Describes a single target file replacement or creation staged inside an <see cref="AssetEditTransaction"/>.
/// </summary>
public sealed class FileEditOperation
{
    private readonly byte[]? _bytes;
    private readonly Stream? _stream;
    private readonly bool _leaveStreamOpen;
    private readonly Func<CancellationToken, Task<Stream>>? _streamFactory;

    private FileEditOperation(
        string targetPath,
        byte[]? bytes,
        Stream? stream,
        bool leaveStreamOpen,
        Func<CancellationToken, Task<Stream>>? streamFactory,
        string? stagedSourceFilePath,
        string? expectedOriginalSha256,
        bool allowCreateNew,
        string? label,
        bool deleteTarget)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Target file path is required.", nameof(targetPath));
        }

        TargetPath = targetPath;
        _bytes = bytes;
        _stream = stream;
        _leaveStreamOpen = leaveStreamOpen;
        _streamFactory = streamFactory;
        StagedSourceFilePath = stagedSourceFilePath;
        ExpectedOriginalSha256 = expectedOriginalSha256;
        AllowCreateNew = allowCreateNew;
        Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        DeleteTarget = deleteTarget;
    }

    /// <summary>Target live file path to replace or create.</summary>
    public string TargetPath { get; }

    /// <summary>Optional lowercase SHA-256 expected on disk prior to commit.</summary>
    public string? ExpectedOriginalSha256 { get; }

    /// <summary>Whether creating a brand-new target file is permitted when it does not exist on disk.</summary>
    public bool AllowCreateNew { get; }

    /// <summary>Optional human-readable label for diagnostics and journal inspection.</summary>
    public string? Label { get; }

    /// <summary>Whether this operation removes the existing target after staging.
    /// The transaction keeps a verified backup so rollback restores it.</summary>
    public bool DeleteTarget { get; }

    /// <summary>Optional source file path when created via <see cref="FromStagedFile"/>.</summary>
    public string? StagedSourceFilePath { get; }

    /// <summary>Creates a file edit operation from an in-memory byte payload.</summary>
    public static FileEditOperation FromBytes(
        string targetPath,
        byte[] content,
        string? expectedOriginalSha256 = null,
        bool allowCreateNew = false,
        string? label = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        byte[] copy = new byte[content.Length];
        Buffer.BlockCopy(content, 0, copy, 0, content.Length);
        return new FileEditOperation(
            targetPath,
            bytes: copy,
            stream: null,
            leaveStreamOpen: true,
            streamFactory: null,
            stagedSourceFilePath: null,
            expectedOriginalSha256: expectedOriginalSha256,
            allowCreateNew: allowCreateNew,
            label: label,
            deleteTarget: false);
    }

    /// <summary>Creates a file edit operation from an already-open readable stream.</summary>
    public static FileEditOperation FromStream(
        string targetPath,
        Stream contentStream,
        bool leaveOpen = true,
        string? expectedOriginalSha256 = null,
        bool allowCreateNew = false,
        string? label = null)
    {
        ArgumentNullException.ThrowIfNull(contentStream);
        if (!contentStream.CanRead)
        {
            throw new ArgumentException("Content stream must be readable.", nameof(contentStream));
        }

        return new FileEditOperation(
            targetPath,
            bytes: null,
            stream: contentStream,
            leaveStreamOpen: leaveOpen,
            streamFactory: null,
            stagedSourceFilePath: null,
            expectedOriginalSha256: expectedOriginalSha256,
            allowCreateNew: allowCreateNew,
            label: label,
            deleteTarget: false);
    }

    /// <summary>Creates a file edit operation from an async stream factory invoked during staging.</summary>
    public static FileEditOperation FromStreamFactory(
        string targetPath,
        Func<CancellationToken, Task<Stream>> streamFactory,
        string? expectedOriginalSha256 = null,
        bool allowCreateNew = false,
        string? label = null)
    {
        ArgumentNullException.ThrowIfNull(streamFactory);
        return new FileEditOperation(
            targetPath,
            bytes: null,
            stream: null,
            leaveStreamOpen: false,
            streamFactory: streamFactory,
            stagedSourceFilePath: null,
            expectedOriginalSha256: expectedOriginalSha256,
            allowCreateNew: allowCreateNew,
            label: label,
            deleteTarget: false);
    }

    /// <summary>Creates a file edit operation by copying payload bytes from an existing staged file on disk.</summary>
    public static FileEditOperation FromStagedFile(
        string targetPath,
        string stagedSourceFilePath,
        string? expectedOriginalSha256 = null,
        bool allowCreateNew = false,
        string? label = null)
    {
        if (string.IsNullOrWhiteSpace(stagedSourceFilePath))
        {
            throw new ArgumentException("Staged source file path is required.", nameof(stagedSourceFilePath));
        }

        return new FileEditOperation(
            targetPath,
            bytes: null,
            stream: null,
            leaveStreamOpen: false,
            streamFactory: null,
            stagedSourceFilePath: stagedSourceFilePath,
            expectedOriginalSha256: expectedOriginalSha256,
            allowCreateNew: allowCreateNew,
            label: label,
            deleteTarget: false);
    }

    /// <summary>Creates a transactional deletion of an existing file.</summary>
    public static FileEditOperation Delete(
        string targetPath,
        string? expectedOriginalSha256 = null,
        string? label = null) =>
        new(
            targetPath,
            bytes: Array.Empty<byte>(),
            stream: null,
            leaveStreamOpen: true,
            streamFactory: null,
            stagedSourceFilePath: null,
            expectedOriginalSha256: expectedOriginalSha256,
            allowCreateNew: false,
            label: label,
            deleteTarget: true);

    internal async Task<(string Sha256, long Length)> WritePayloadToStreamAsync(
        FileStream destination,
        CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;

        if (_bytes != null)
        {
            if (_bytes.Length > 0)
            {
                await destination.WriteAsync(_bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                hasher.AppendData(_bytes);
                totalBytes = _bytes.Length;
            }
        }
        else if (_stream != null)
        {
            try
            {
                if (_stream.CanSeek)
                {
                    _stream.Position = 0;
                }

                totalBytes = await CopyWithHashAsync(_stream, destination, hasher, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!_leaveStreamOpen)
                {
                    _stream.Dispose();
                }
            }
        }
        else if (_streamFactory != null)
        {
            await using Stream source = await _streamFactory(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Stream factory returned null.");
            if (!source.CanRead)
            {
                throw new InvalidOperationException("Stream returned by stream factory is not readable.");
            }

            if (source.CanSeek)
            {
                source.Position = 0;
            }

            totalBytes = await CopyWithHashAsync(source, destination, hasher, cancellationToken).ConfigureAwait(false);
        }
        else if (StagedSourceFilePath != null)
        {
            await using var source = new FileStream(
                StagedSourceFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.SequentialScan);
            totalBytes = await CopyWithHashAsync(source, destination, hasher, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException("FileEditOperation has no content provider.");
        }

        destination.Flush(flushToDisk: true);
        string sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
        return (sha256, totalBytes);
    }

    private static async Task<long> CopyWithHashAsync(
        Stream source,
        Stream destination,
        IncrementalHash hasher,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            hasher.AppendData(buffer, 0, read);
            total += read;
        }

        return total;
    }
}

/// <summary>
/// Summary of a staged sibling temp file participating in the current transaction.
/// </summary>
public sealed record StagedFileEntrySnapshot(
    int OperationIndex,
    string TargetPath,
    string StagedFilePath,
    string StagedSha256,
    long StagedByteLength,
    string? Label);

/// <summary>
/// Context supplied to independent pre-commit staged-file verification callbacks.
/// </summary>
public sealed record StagedFileVerificationContext(
    string TransactionId,
    int OperationIndex,
    string TargetPath,
    string StagedFilePath,
    string StagedSha256,
    long StagedByteLength,
    string? OriginalSha256,
    bool ExistedBefore,
    string? Label,
    IReadOnlyList<StagedFileEntrySnapshot> AllStagedFiles);

/// <summary>
/// Outcome of an independent pre-commit staged-file verification check.
/// </summary>
public sealed record StagedFileVerificationResult(
    bool IsValid,
    string? FailureReason = null,
    IReadOnlyList<string>? Diagnostics = null,
    int LoadedSerializedFileCount = 0,
    int LoadedObjectCount = 0)
{
    public static StagedFileVerificationResult Passed(
        int loadedSerializedFileCount = 0,
        int loadedObjectCount = 0,
        IReadOnlyList<string>? diagnostics = null) =>
        new(
            IsValid: true,
            FailureReason: null,
            Diagnostics: diagnostics ?? Array.Empty<string>(),
            LoadedSerializedFileCount: loadedSerializedFileCount,
            LoadedObjectCount: loadedObjectCount);

    public static StagedFileVerificationResult Failed(
        string reason,
        IReadOnlyList<string>? diagnostics = null) =>
        new(
            IsValid: false,
            FailureReason: string.IsNullOrWhiteSpace(reason) ? "Staged file verification failed." : reason,
            Diagnostics: diagnostics ?? Array.Empty<string>(),
            LoadedSerializedFileCount: 0,
            LoadedObjectCount: 0);
}

/// <summary>
/// Details of a single staged file that failed pre-commit verification.
/// </summary>
public sealed record StagedFileVerificationFailure(
    int OperationIndex,
    string TargetPath,
    string StagedFilePath,
    string Reason,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Details of an optimistic concurrency mismatch detected before committing edits.
/// </summary>
public sealed record ConcurrentModificationConflict(
    string TargetPath,
    string? ExpectedOriginalSha256,
    string? ActualSha256,
    string Reason);

/// <summary>
/// Configurable backup mode and disk-retention limits for committed transaction backups.
/// </summary>
public sealed record TransactionBackupPolicy
{
    public TransactionBackupMode Mode { get; init; } = TransactionBackupMode.Required;

    /// <summary>Optional cap on total bytes stored across retained backup folders.</summary>
    public long? MaxTotalBackupBytes { get; init; }

    /// <summary>Optional cap on number of retained committed transaction backup folders.</summary>
    public int? MaxBackupTransactions { get; init; }

    /// <summary>Optional maximum age for retained committed transaction backup folders.</summary>
    public TimeSpan? MaxBackupAge { get; init; }

    public static TransactionBackupPolicy Default { get; } = new()
    {
        Mode = TransactionBackupMode.Required
    };

    public static TransactionBackupPolicy OptionalDefault { get; } = new()
    {
        Mode = TransactionBackupMode.Optional
    };

    public static TransactionBackupPolicy DisabledTransientOnly { get; } = new()
    {
        Mode = TransactionBackupMode.Disabled
    };

    public void Validate()
    {
        if (MaxTotalBackupBytes.HasValue && MaxTotalBackupBytes.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTotalBackupBytes), "MaxTotalBackupBytes cannot be negative.");
        }

        if (MaxBackupTransactions.HasValue && MaxBackupTransactions.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBackupTransactions), "MaxBackupTransactions cannot be negative.");
        }

        if (MaxBackupAge.HasValue && MaxBackupAge.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBackupAge), "MaxBackupAge cannot be negative.");
        }
    }
}

/// <summary>
/// Context supplied to post-apply independent verification callbacks during the Verifying stage.
/// </summary>
public sealed record PostApplyVerificationContext(
    string TransactionId,
    int OperationIndex,
    string TargetPath,
    string WrittenSha256,
    long WrittenByteLength,
    string? OriginalSha256,
    string? BackupPath,
    bool ExistedBefore,
    bool DeleteTarget,
    string? Label,
    IReadOnlyList<TransactionFileJournalEntry> AllEntries);

/// <summary>
/// Configuration for executing an <see cref="AssetEditTransaction"/>.
/// </summary>
public sealed record AssetEditTransactionOptions
{
    /// <summary>Directory where durable JSON write-ahead journals are persisted.</summary>
    public required string JournalDirectory { get; init; }

    /// <summary>Optional directory where per-transaction backups are stored. Defaults to a "backups" subdirectory under <see cref="JournalDirectory"/>.</summary>
    public string? BackupDirectory { get; init; }

    /// <summary>Optional authorized root directory enforced via <see cref="SafePathValidator.ValidateTargetWithinRoot"/> on all target and staged temp paths.</summary>
    public string? RootDirectory { get; init; }

    /// <summary>Backup mode and retention policy.</summary>
    public TransactionBackupPolicy BackupPolicy { get; init; } = TransactionBackupPolicy.Default;

    /// <summary>Optional independent verification callback executed on every staged temp file before any live target file is modified.</summary>
    public Func<StagedFileVerificationContext, CancellationToken, Task<StagedFileVerificationResult>>? StagedFileVerifier { get; init; }

    /// <summary>Optional independent verification callback executed on live written files during the Verifying stage before marking committed.</summary>
    public Func<PostApplyVerificationContext, CancellationToken, Task<StagedFileVerificationResult>>? PostApplyVerifier { get; init; }

    /// <summary>When true (default), performs mandatory independent reopen validation on written UnityFS, SerializedFile, .resS/.resource, and Addressables catalog targets before marking committed.</summary>
    public bool RequireIndependentReopenValidation { get; init; } = true;

    /// <summary>Optional fault-injection seam for deterministic failure and rollback testing.</summary>
    public ITransactionFaultInjector? FaultInjector { get; init; }

    /// <summary>Optional custom symlink probe forwarded to <see cref="SafePathValidator"/> for deterministic security testing.</summary>
    public Func<string, SymlinkProbeResult>? SymlinkProbe { get; init; }

    /// <summary>When true, invokes <see cref="AssetEditTransaction.PruneBackups"/> immediately after durable commit if retention limits are configured.</summary>
    public bool AutoPruneBackupsOnCommit { get; init; }

    /// <summary>Optional UTC clock source for deterministic timestamp testing.</summary>
    public Func<DateTimeOffset>? Clock { get; init; }
}

/// <summary>
/// Per-file durable state entry inside <see cref="AssetEditTransactionJournal"/>.
/// </summary>
public sealed record TransactionFileJournalEntry
{
    public int Index { get; init; }
    public string OriginalPath { get; init; } = string.Empty;
    public string TempStagedPath { get; init; } = string.Empty;
    public string? BackupPath { get; init; }
    public bool ExistedBefore { get; init; }
    public string? OriginalSha256 { get; init; }
    public long OriginalLength { get; init; }
    public DateTimeOffset? OriginalLastWriteTimeUtc { get; init; }
    public bool DeleteTarget { get; init; }
    public string ExpectedNewSha256 { get; init; } = string.Empty;
    public long ExpectedNewLength { get; init; }
    public string? Label { get; init; }
    public TransactionFileStepState StepState { get; init; } = TransactionFileStepState.Pending;
    public string? StepMessage { get; init; }
}

/// <summary>
/// Durable write-ahead JSON journal recording multi-file transaction state transitions,
/// cryptographic hashes, temp/backup locations, and manual recovery guidance when needed.
/// </summary>
public sealed record AssetEditTransactionJournal
{
    public int SchemaVersion { get; init; } = AssetEditTransaction.CurrentJournalSchemaVersion;
    public string TransactionId { get; init; } = string.Empty;
    public TransactionJournalState State { get; init; } = TransactionJournalState.Staged;
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
    public string? RootDirectory { get; init; }
    public string JournalFilePath { get; init; } = string.Empty;
    public string BackupDirectory { get; init; } = string.Empty;
    public TransactionBackupMode BackupMode { get; init; } = TransactionBackupMode.Required;
    public bool BackupsAreTransient { get; init; }
    public bool BackupsPruned { get; init; }
    public string? FailureReason { get; init; }
    public IReadOnlyList<string> ManualRecoveryInstructions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CreatedDirectories { get; init; } = Array.Empty<string>();
    public IReadOnlyList<TransactionFileJournalEntry> Entries { get; init; } = Array.Empty<TransactionFileJournalEntry>();
    public IReadOnlyList<TransactionJournalState> StateHistory { get; init; } = Array.Empty<TransactionJournalState>();
}

/// <summary>
/// Structured outcome of an <see cref="AssetEditTransaction"/> execution.
/// </summary>
public sealed record TransactionResult
{
    public string TransactionId { get; init; } = string.Empty;
    public TransactionStatus Status { get; init; }
    public bool IsSuccess => Status == TransactionStatus.Committed;
    public string? JournalPath { get; init; }
    public string? BackupTransactionDirectory { get; init; }
    public string? FailureReason { get; init; }
    public AssetEditTransactionJournal? Journal { get; init; }
    public IReadOnlyList<ConcurrentModificationConflict> ConcurrencyConflicts { get; init; } = Array.Empty<ConcurrentModificationConflict>();
    public IReadOnlyList<StagedFileVerificationFailure> VerificationFailures { get; init; } = Array.Empty<StagedFileVerificationFailure>();
    public IReadOnlyList<string> ValidationErrors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ManualRecoveryInstructions { get; init; } = Array.Empty<string>();
    public BackupPruneReport? PruneReport { get; init; }
}

/// <summary>
/// Optional settings for crash recovery via <see cref="AssetEditTransaction.RecoverIncompleteTransactionsAsync"/>.
/// </summary>
public sealed record TransactionRecoveryOptions
{
    public ITransactionFaultInjector? FaultInjector { get; init; }
    public Func<string, SymlinkProbeResult>? SymlinkProbe { get; init; }
    public Func<DateTimeOffset>? Clock { get; init; }
}

/// <summary>
/// Recovery outcome for a single incomplete journal discovered during crash recovery.
/// </summary>
public sealed record TransactionRecoveryEntry(
    string TransactionId,
    string JournalFilePath,
    TransactionJournalState? InitialState,
    TransactionJournalState FinalState,
    int RestoredFileCount,
    int DeletedNewFileCount,
    int CleanedTempFileCount,
    bool RequiresManualRecovery,
    string? Summary,
    IReadOnlyList<string> ManualRecoveryInstructions);

/// <summary>
/// Aggregate report produced by <see cref="AssetEditTransaction.RecoverIncompleteTransactionsAsync"/>.
/// </summary>
public sealed record TransactionRecoveryReport(
    string JournalDirectory,
    int ScannedJournalCount,
    int SkippedTerminalCount,
    int RecoveredCount,
    int RecoveryRequiredCount,
    int CleanedOrphanJournalTempFileCount,
    IReadOnlyList<TransactionRecoveryEntry> Entries)
{
    public bool HasManualRecoveryRequired => RecoveryRequiredCount > 0;
}

/// <summary>
/// Summary produced by <see cref="AssetEditTransaction.PruneBackups"/>.
/// </summary>
public sealed record BackupPruneReport(
    string BackupDirectory,
    int PrunedTransactionCount,
    int RetainedTransactionCount,
    int ProtectedTransactionCount,
    long ReclaimedBytes,
    long RetainedBytes,
    long ProtectedBytes,
    IReadOnlyList<string> PrunedTransactionIds,
    IReadOnlyList<string> RetainedTransactionIds,
    IReadOnlyList<string> ProtectedTransactionIds,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Crash-safe multi-file edit transaction engine featuring sibling temp staging, independent pre-commit
/// verification, optimistic SHA-256 concurrency checks, durable write-ahead journaling, verified backups,
/// per-file atomic replacement, automatic rollback, explicit crash recovery, and retention-based pruning.
/// </summary>
public static class AssetEditTransaction
{
    public const int CurrentJournalSchemaVersion = 1;
    public const string JournalFileSuffix = ".txjournal.json";
    public const string StagedTempMarker = ".assetstudio-tmp.";
    public const string RestoreTempMarker = ".assetstudio-restore.";

    private const string JournalTempToken = ".tmp.";
    private const string DefaultBackupsSubdirectoryName = "backups";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JournalJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Captures the current existence, SHA-256 digest, byte length, and UTC modification timestamp of a file.
    /// </summary>
    public static FileFingerprint CaptureFileFingerprint(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            return new FileFingerprint(fullPath, Exists: false, Sha256: null, Length: 0, LastWriteTimeUtc: null);
        }

        var info = new FileInfo(fullPath);
        DateTimeOffset lastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        var (sha256, length) = ComputeFileSha256AndLength(fullPath);
        return new FileFingerprint(fullPath, Exists: true, Sha256: sha256, Length: length, LastWriteTimeUtc: lastWriteUtc);
    }

    /// <summary>
    /// Reads and validates a persisted <see cref="AssetEditTransactionJournal"/> from disk.
    /// </summary>
    public static AssetEditTransactionJournal ReadJournal(string journalFilePath)
    {
        if (string.IsNullOrWhiteSpace(journalFilePath))
        {
            throw new ArgumentException("Journal file path is required.", nameof(journalFilePath));
        }

        string fullPath = Path.GetFullPath(journalFilePath);
        byte[] bytes = File.ReadAllBytes(fullPath);
        AssetEditTransactionJournal? journal = JsonSerializer.Deserialize<AssetEditTransactionJournal>(bytes, JournalJsonOptions);
        if (journal == null)
        {
            throw new InvalidDataException($"Journal file '{fullPath}' deserialized to null.");
        }

        if (journal.SchemaVersion != CurrentJournalSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported transaction journal schema version {journal.SchemaVersion} in '{fullPath}' (expected {CurrentJournalSchemaVersion}).");
        }

        if (string.IsNullOrWhiteSpace(journal.TransactionId)
            || !SafePathValidator.TryNormalizeRelativePath(journal.TransactionId, out string normalizedTxId, out _)
            || normalizedTxId.Contains('/')
            || !string.Equals(normalizedTxId, journal.TransactionId, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Journal file '{fullPath}' has a missing or unsafe TransactionId '{journal.TransactionId}'.");
        }

        if (journal.Entries == null)
        {
            throw new InvalidDataException($"Journal file '{fullPath}' has null Entries.");
        }

        for (int i = 0; i < journal.Entries.Count; i++)
        {
            if (journal.Entries[i] == null)
            {
                throw new InvalidDataException($"Journal file '{fullPath}' contains a null entry at index {i}.");
            }
        }

        if (journal.CreatedDirectories == null)
        {
            throw new InvalidDataException($"Journal file '{fullPath}' has null CreatedDirectories.");
        }

        for (int i = 0; i < journal.CreatedDirectories.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(journal.CreatedDirectories[i]) || ContainsControlCharacters(journal.CreatedDirectories[i]))
            {
                throw new InvalidDataException($"Journal file '{fullPath}' contains an invalid CreatedDirectories entry at index {i}.");
            }
        }

        if (journal.ManualRecoveryInstructions == null)
        {
            throw new InvalidDataException($"Journal file '{fullPath}' has null ManualRecoveryInstructions.");
        }

        if (!string.IsNullOrWhiteSpace(journal.BackupDirectory) && ContainsControlCharacters(journal.BackupDirectory))
        {
            throw new InvalidDataException($"Journal file '{fullPath}' contains control characters in BackupDirectory.");
        }

        if (!string.IsNullOrWhiteSpace(journal.RootDirectory) && ContainsControlCharacters(journal.RootDirectory))
        {
            throw new InvalidDataException($"Journal file '{fullPath}' contains control characters in RootDirectory.");
        }

        return journal;
    }

    /// <summary>
    /// Synchronously executes a multi-file edit transaction.
    /// </summary>
    public static TransactionResult Execute(
        IReadOnlyList<FileEditOperation> operations,
        AssetEditTransactionOptions options)
    {
        return ExecuteAsync(operations, options, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Executes a crash-safe multi-file edit transaction with staging, verification, concurrency checks,
    /// durable write-ahead journaling, verified backups, per-file atomic replacement, and automatic rollback.
    /// </summary>
    public static async Task<TransactionResult> ExecuteAsync(
        IReadOnlyList<FileEditOperation> operations,
        AssetEditTransactionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(options);

        DateTimeOffset NowUtc() => options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

        DateTimeOffset createdUtc = NowUtc();
        string txId = CreateTransactionId(createdUtc);

        var validationErrors = new List<string>();
        TransactionBackupPolicy backupPolicy = options.BackupPolicy ?? TransactionBackupPolicy.Default;
        try
        {
            backupPolicy.Validate();
        }
        catch (Exception ex)
        {
            validationErrors.Add(ex.Message);
        }

        if (operations.Count == 0)
        {
            validationErrors.Add("At least one file edit operation is required.");
        }

        string? fullJournalDir = ValidateDirectoryOption(options.JournalDirectory, "JournalDirectory", options.SymlinkProbe, validationErrors);
        string? fullBackupDir = ValidateDirectoryOption(
            string.IsNullOrWhiteSpace(options.BackupDirectory) && fullJournalDir != null
                ? Path.Combine(fullJournalDir, DefaultBackupsSubdirectoryName)
                : options.BackupDirectory,
            "BackupDirectory",
            options.SymlinkProbe,
            validationErrors);

        string? fullRootDir = null;
        if (!string.IsNullOrWhiteSpace(options.RootDirectory))
        {
            fullRootDir = ValidateDirectoryOption(options.RootDirectory, "RootDirectory", options.SymlinkProbe, validationErrors);
        }

        if (validationErrors.Count > 0 || fullJournalDir == null || fullBackupDir == null)
        {
            return new TransactionResult
            {
                TransactionId = txId,
                Status = TransactionStatus.ValidationFailed,
                FailureReason = string.Join(" ", validationErrors),
                ValidationErrors = validationErrors.AsReadOnly()
            };
        }

        string journalPath = Path.Combine(fullJournalDir, txId + JournalFileSuffix);
        string txBackupDir = Path.Combine(fullBackupDir, txId);
        if (!TryValidatePathForWrite(journalPath, fullJournalDir, options.SymlinkProbe, out string? journalPathErr))
        {
            validationErrors.Add($"Unsafe journal path '{journalPath}': {journalPathErr}");
        }

        if (!TryValidateDirectoryUnderRoot(fullBackupDir, txBackupDir, options.SymlinkProbe, out string? backupDirErr))
        {
            validationErrors.Add($"Unsafe backup directory '{txBackupDir}': {backupDirErr}");
        }

        var planned = new List<PlannedOperation>(operations.Count);
        var seenTargets = new HashSet<string>(SafePathValidator.PathComparer);

        for (int i = 0; i < operations.Count; i++)
        {
            FileEditOperation? op = operations[i];
            if (op == null)
            {
                validationErrors.Add($"Operation at index {i} is null.");
                continue;
            }

            if (ContainsControlCharacters(op.TargetPath))
            {
                validationErrors.Add($"Operation {i} target path contains NUL or control characters.");
                continue;
            }

            string fullTarget;
            try
            {
                fullTarget = NormalizeFullPath(op.TargetPath);
            }
            catch (Exception ex)
            {
                validationErrors.Add($"Operation {i} target path '{op.TargetPath}' is invalid: {ex.Message}");
                continue;
            }

            if (!TryValidatePathForWrite(fullTarget, fullRootDir, options.SymlinkProbe, out string? targetErr))
            {
                validationErrors.Add($"Operation {i} target path '{op.TargetPath}' blocked by path security validation: {targetErr}");
                continue;
            }

            if (SafePathValidator.IsPathWithinRoot(fullJournalDir, fullTarget, allowEqualToRoot: true)
                || SafePathValidator.IsPathWithinRoot(fullBackupDir, fullTarget, allowEqualToRoot: true))
            {
                validationErrors.Add($"Operation {i} target path '{fullTarget}' cannot reside inside the journal or backup directory.");
                continue;
            }

            if (!seenTargets.Add(fullTarget))
            {
                validationErrors.Add($"Duplicate target path '{fullTarget}' in transaction.");
                continue;
            }

            if (Directory.Exists(fullTarget))
            {
                validationErrors.Add($"Operation {i} target path '{fullTarget}' points to an existing directory.");
                continue;
            }

            string? targetParentDir = Path.GetDirectoryName(fullTarget);
            if (string.IsNullOrEmpty(targetParentDir))
            {
                validationErrors.Add($"Operation {i} target path '{fullTarget}' has no parent directory.");
                continue;
            }

            string tempStagedPath = $"{fullTarget}{StagedTempMarker}{txId}";
            if (!TryValidatePathForWrite(tempStagedPath, fullRootDir, options.SymlinkProbe, out string? tempErr))
            {
                validationErrors.Add($"Operation {i} staged temp path '{tempStagedPath}' blocked by path security validation: {tempErr}");
                continue;
            }

            string backupFileName = $"{i:D4}_{SanitizeFileNameForBackup(Path.GetFileName(fullTarget))}.bak";
            string backupPath = Path.Combine(txBackupDir, backupFileName);
            if (!TryValidatePathForWrite(backupPath, fullBackupDir, options.SymlinkProbe, out string? backupErr))
            {
                validationErrors.Add($"Operation {i} backup path '{backupPath}' blocked by path security validation: {backupErr}");
                continue;
            }

            string? normalizedExpectedSha = null;
            if (op.ExpectedOriginalSha256 != null)
            {
                if (!TryNormalizeSha256(op.ExpectedOriginalSha256, out normalizedExpectedSha))
                {
                    validationErrors.Add($"Operation {i} ExpectedOriginalSha256 '{op.ExpectedOriginalSha256}' is not a valid 64-character hex SHA-256 digest.");
                    continue;
                }
            }

            if (op.StagedSourceFilePath != null)
            {
                if (ContainsControlCharacters(op.StagedSourceFilePath))
                {
                    validationErrors.Add($"Operation {i} staged source path contains control characters.");
                    continue;
                }

                string fullSource;
                try
                {
                    fullSource = Path.GetFullPath(op.StagedSourceFilePath);
                }
                catch (Exception ex)
                {
                    validationErrors.Add($"Operation {i} staged source path '{op.StagedSourceFilePath}' is invalid: {ex.Message}");
                    continue;
                }

                if (!File.Exists(fullSource))
                {
                    validationErrors.Add($"Operation {i} staged source file does not exist: '{fullSource}'.");
                    continue;
                }
            }

            planned.Add(new PlannedOperation(
                Index: i,
                Operation: op,
                FullTargetPath: fullTarget,
                TempStagedPath: tempStagedPath,
                BackupPath: backupPath,
                ExplicitExpectedOriginalSha256: normalizedExpectedSha));
        }

        if (validationErrors.Count > 0)
        {
            return new TransactionResult
            {
                TransactionId = txId,
                Status = TransactionStatus.ValidationFailed,
                FailureReason = string.Join(" ", validationErrors),
                ValidationErrors = validationErrors.AsReadOnly()
            };
        }

        // Capture pre-staging live fingerprints and validate optimistic concurrency expectations (zero disk writes).
        var initialConflicts = new List<ConcurrentModificationConflict>();
        var initialFingerprints = new FileFingerprint[planned.Count];

        for (int i = 0; i < planned.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new TransactionResult
                {
                    TransactionId = txId,
                    Status = TransactionStatus.Canceled,
                    FailureReason = "Transaction canceled before staging."
                };
            }

            PlannedOperation item = planned[i];
            FileFingerprint fp = CaptureFileFingerprint(item.FullTargetPath);
            initialFingerprints[i] = fp;

            if (item.ExplicitExpectedOriginalSha256 != null)
            {
                if (!fp.Exists)
                {
                    initialConflicts.Add(new ConcurrentModificationConflict(
                        TargetPath: item.FullTargetPath,
                        ExpectedOriginalSha256: item.ExplicitExpectedOriginalSha256,
                        ActualSha256: null,
                        Reason: "Target file expected on disk is missing."));
                }
                else if (!string.Equals(fp.Sha256, item.ExplicitExpectedOriginalSha256, StringComparison.Ordinal))
                {
                    initialConflicts.Add(new ConcurrentModificationConflict(
                        TargetPath: item.FullTargetPath,
                        ExpectedOriginalSha256: item.ExplicitExpectedOriginalSha256,
                        ActualSha256: fp.Sha256,
                        Reason: "Target file SHA-256 does not match ExpectedOriginalSha256."));
                }
            }
            else if (!fp.Exists && !item.Operation.AllowCreateNew)
            {
                validationErrors.Add($"Target file '{item.FullTargetPath}' does not exist and AllowCreateNew is false.");
            }

            if (item.Operation.DeleteTarget && !fp.Exists)
            {
                validationErrors.Add($"Delete target '{item.FullTargetPath}' does not exist.");
            }
        }

        if (initialConflicts.Count > 0)
        {
            return new TransactionResult
            {
                TransactionId = txId,
                Status = TransactionStatus.ConcurrentModificationBlocked,
                FailureReason = FormatConcurrencySummary(initialConflicts),
                ConcurrencyConflicts = initialConflicts.AsReadOnly()
            };
        }

        if (validationErrors.Count > 0)
        {
            return new TransactionResult
            {
                TransactionId = txId,
                Status = TransactionStatus.ValidationFailed,
                FailureReason = string.Join(" ", validationErrors),
                ValidationErrors = validationErrors.AsReadOnly()
            };
        }

        // Prepare initial durable journal entries.
        bool backupsAreTransient = backupPolicy.Mode == TransactionBackupMode.Disabled;
        var entries = new TransactionFileJournalEntry[planned.Count];
        for (int i = 0; i < planned.Count; i++)
        {
            PlannedOperation item = planned[i];
            FileFingerprint fp = initialFingerprints[i];
            entries[i] = new TransactionFileJournalEntry
            {
                Index = i,
                OriginalPath = item.FullTargetPath,
                TempStagedPath = item.TempStagedPath,
                BackupPath = fp.Exists ? item.BackupPath : null,
                ExistedBefore = fp.Exists,
                OriginalSha256 = fp.Exists ? fp.Sha256 : null,
                OriginalLength = fp.Exists ? fp.Length : 0,
                OriginalLastWriteTimeUtc = fp.Exists ? fp.LastWriteTimeUtc : null,
                DeleteTarget = item.Operation.DeleteTarget,
                ExpectedNewSha256 = string.Empty,
                ExpectedNewLength = 0,
                Label = item.Operation.Label,
                StepState = TransactionFileStepState.Pending
            };
        }

        var createdDirectories = new List<string>();
        var journal = new AssetEditTransactionJournal
        {
            SchemaVersion = CurrentJournalSchemaVersion,
            TransactionId = txId,
            State = TransactionJournalState.Preparing,
            CreatedUtc = createdUtc,
            UpdatedUtc = createdUtc,
            RootDirectory = fullRootDir,
            JournalFilePath = journalPath,
            BackupDirectory = fullBackupDir,
            BackupMode = backupPolicy.Mode,
            BackupsAreTransient = backupsAreTransient,
            BackupsPruned = false,
            Entries = entries.ToArray(),
            StateHistory = new[] { TransactionJournalState.Preparing }
        };

        bool journalCreated = false;

        var transactionFileKeys = new (string Key, bool Exclusive)[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            transactionFileKeys[i] = (ResourceAccessCoordinator.FileKey(entries[i].OriginalPath), true);
        }

        using var transactionFileLeases = await ResourceAccessCoordinator.Shared
            .AcquireManyAsync(transactionFileKeys, cancellationToken)
            .ConfigureAwait(false);
        using var ownedTransactionKeys = ResourceAccessCoordinator.Shared
            .PushOwnedKeyScope(transactionFileKeys.Select(static k => k.Key));

        try
        {
            // Ensure JournalDirectory exists and persist initial WAL record BEFORE creating any sibling temp file
            // so even a hard crash mid-staging leaves a recoverable record for temp-file cleanup.
            Directory.CreateDirectory(fullJournalDir);
            PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);
            journalCreated = true;

            // Write and flush every staged sibling temporary file and verify written SHA-256.
            for (int i = 0; i < planned.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PlannedOperation item = planned[i];

                options.FaultInjector?.OnStage(new TransactionFaultContext(
                    txId,
                    TransactionFaultStage.BeforeStageWrite,
                    i,
                    item.FullTargetPath,
                    item.TempStagedPath));

                string parentDir = Path.GetDirectoryName(item.FullTargetPath)!;
                int createdDirCountBefore = createdDirectories.Count;
                EnsureParentDirectoriesTracked(parentDir, fullRootDir, createdDirectories);
                if (createdDirectories.Count > createdDirCountBefore)
                {
                    journal = journal with
                    {
                        UpdatedUtc = NowUtc(),
                        CreatedDirectories = createdDirectories.ToArray()
                    };
                    PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);
                }

                if (!TryValidatePathForWrite(item.TempStagedPath, fullRootDir, options.SymlinkProbe, out string? tempWriteErr))
                {
                    throw new InvalidDataException($"Staged temp path '{item.TempStagedPath}' failed security validation: {tempWriteErr}");
                }

                string stagedSha;
                long stagedLen;
                await using (var fs = new FileStream(
                    item.TempStagedPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    FileOptions.SequentialScan))
                {
                    (stagedSha, stagedLen) = await item.Operation.WritePayloadToStreamAsync(fs, cancellationToken).ConfigureAwait(false);
                }

                // Independently re-read staged file from disk to verify flushed SHA-256 and length.
                var (diskSha, diskLen) = ComputeFileSha256AndLength(item.TempStagedPath);
                if (!string.Equals(diskSha, stagedSha, StringComparison.Ordinal) || diskLen != stagedLen)
                {
                    throw new IOException(
                        $"Staged file integrity verification failed for '{item.TempStagedPath}': expected {stagedSha} ({stagedLen} bytes), read {diskSha} ({diskLen} bytes).");
                }

                entries[i] = entries[i] with
                {
                    ExpectedNewSha256 = stagedSha,
                    ExpectedNewLength = stagedLen,
                    StepState = TransactionFileStepState.Staged,
                    StepMessage = "Staged and hash-verified on disk."
                };

                journal = journal with
                {
                    UpdatedUtc = NowUtc(),
                    CreatedDirectories = createdDirectories.ToArray(),
                    Entries = entries.ToArray()
                };
                PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);

                options.FaultInjector?.OnStage(new TransactionFaultContext(
                    txId,
                    TransactionFaultStage.AfterStageWrite,
                    i,
                    item.FullTargetPath,
                    item.TempStagedPath));
            }

            // Transition WAL from Preparing -> Staged once every staged temp file is flushed and hash-verified.
            journal = WithStateTransition(journal, TransactionJournalState.Staged, NowUtc()) with
            {
                CreatedDirectories = createdDirectories.ToArray(),
                Entries = entries.ToArray()
            };
            PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);

            // Run independent pre-commit verification gate on ALL staged temp files BEFORE touching live targets.
            if (options.StagedFileVerifier != null)
            {
                var allStaged = new StagedFileEntrySnapshot[planned.Count];
                for (int i = 0; i < planned.Count; i++)
                {
                    allStaged[i] = new StagedFileEntrySnapshot(
                        OperationIndex: i,
                        TargetPath: entries[i].OriginalPath,
                        StagedFilePath: entries[i].TempStagedPath,
                        StagedSha256: entries[i].ExpectedNewSha256,
                        StagedByteLength: entries[i].ExpectedNewLength,
                        Label: entries[i].Label);
                }

                IReadOnlyList<StagedFileEntrySnapshot> allStagedReadOnly = Array.AsReadOnly(allStaged);
                var verificationFailures = new List<StagedFileVerificationFailure>();

                for (int i = 0; i < planned.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var verifyCtx = new StagedFileVerificationContext(
                        TransactionId: txId,
                        OperationIndex: i,
                        TargetPath: entries[i].OriginalPath,
                        StagedFilePath: entries[i].TempStagedPath,
                        StagedSha256: entries[i].ExpectedNewSha256,
                        StagedByteLength: entries[i].ExpectedNewLength,
                        OriginalSha256: entries[i].OriginalSha256,
                        ExistedBefore: entries[i].ExistedBefore,
                        Label: entries[i].Label,
                        AllStagedFiles: allStagedReadOnly);

                    StagedFileVerificationResult verifyResult;
                    try
                    {
                        verifyResult = await options.StagedFileVerifier(verifyCtx, cancellationToken).ConfigureAwait(false)
                            ?? StagedFileVerificationResult.Failed("Verification callback returned null.");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        verifyResult = StagedFileVerificationResult.Failed(
                            $"Verification callback threw {ex.GetType().Name}: {ex.Message}",
                            new[] { ex.Message });
                    }

                    if (!verifyResult.IsValid)
                    {
                        string reason = string.IsNullOrWhiteSpace(verifyResult.FailureReason)
                            ? "Staged file failed independent verification."
                            : verifyResult.FailureReason;
                        verificationFailures.Add(new StagedFileVerificationFailure(
                            OperationIndex: i,
                            TargetPath: entries[i].OriginalPath,
                            StagedFilePath: entries[i].TempStagedPath,
                            Reason: reason,
                            Diagnostics: verifyResult.Diagnostics ?? Array.Empty<string>()));
                        entries[i] = entries[i] with
                        {
                            StepState = TransactionFileStepState.Failed,
                            StepMessage = reason
                        };
                    }
                }

                if (verificationFailures.Count > 0)
                {
                    string failureSummary = string.Join("; ", verificationFailures.Select(static f => $"{f.TargetPath}: {f.Reason}"));
                    CleanupStagedTempFiles(entries, fullRootDir, options.SymlinkProbe);
                    CleanupCreatedEmptyDirectories(createdDirectories, fullRootDir);

                    journal = WithStateTransition(journal, TransactionJournalState.RolledBack, NowUtc()) with
                    {
                        BackupsPruned = true,
                        FailureReason = $"Independent pre-commit verification failed: {failureSummary}",
                        Entries = entries.ToArray()
                    };
                    PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);

                    return new TransactionResult
                    {
                        TransactionId = txId,
                        Status = TransactionStatus.VerificationFailed,
                        JournalPath = journalPath,
                        FailureReason = journal.FailureReason,
                        Journal = journal,
                        VerificationFailures = verificationFailures.AsReadOnly()
                    };
                }
            }

            options.FaultInjector?.OnStage(new TransactionFaultContext(
                txId,
                TransactionFaultStage.AfterVerification,
                -1,
                null,
                journalPath));

            // Re-verify live target hashes right before creating backups (detects concurrent writes during staging/verification).
            List<ConcurrentModificationConflict> preBackupConflicts = CheckLiveConcurrency(entries, fullRootDir, options.SymlinkProbe);
            if (preBackupConflicts.Count > 0)
            {
                return AbortForConcurrencyBeforeMutation(
                    txId,
                    journal,
                    entries,
                    createdDirectories,
                    fullJournalDir,
                    fullRootDir,
                    txBackupDir,
                    options.SymlinkProbe,
                    NowUtc(),
                    preBackupConflicts);
            }

            // Create and SHA-256-verify durable backups for every existing target BEFORE modifying any live file.
            // Even when BackupMode == Disabled, transient rollback snapshots are kept until Committed is flushed.
            bool anyExistingFile = entries.Any(static e => e.ExistedBefore);
            if (anyExistingFile)
            {
                Directory.CreateDirectory(fullBackupDir);
                Directory.CreateDirectory(txBackupDir);
            }

            for (int i = 0; i < entries.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TransactionFileJournalEntry entry = entries[i];

                if (entry.ExistedBefore)
                {
                    string backupPath = entry.BackupPath
                        ?? throw new InvalidOperationException($"Missing backup path for existing target '{entry.OriginalPath}'.");
                    if (!TryValidatePathForWrite(backupPath, fullBackupDir, options.SymlinkProbe, out string? bakPathErr))
                    {
                        throw new InvalidDataException($"Backup path '{backupPath}' failed security validation: {bakPathErr}");
                    }

                    string? copyActualSha = CopyAndVerifyBackupFile(
                        entry.OriginalPath,
                        backupPath,
                        fullBackupDir,
                        options.SymlinkProbe,
                        entry.OriginalSha256!,
                        entry.OriginalLength,
                        out bool sourceChangedDuringCopy);

                    if (sourceChangedDuringCopy)
                    {
                        var copyConflict = new List<ConcurrentModificationConflict>
                        {
                            new(
                                TargetPath: entry.OriginalPath,
                                ExpectedOriginalSha256: entry.OriginalSha256,
                                ActualSha256: copyActualSha,
                                Reason: "Target file changed concurrently while creating pre-commit backup.")
                        };

                        return AbortForConcurrencyBeforeMutation(
                            txId,
                            journal,
                            entries,
                            createdDirectories,
                            fullJournalDir,
                            fullRootDir,
                            txBackupDir,
                            options.SymlinkProbe,
                            NowUtc(),
                            copyConflict);
                    }

                    entries[i] = entry with
                    {
                        StepState = TransactionFileStepState.BackedUp,
                        StepMessage = "Verified backup created."
                    };
                }
                else
                {
                    entries[i] = entry with
                    {
                        StepState = TransactionFileStepState.BackedUp,
                        StepMessage = "New file; no prior backup required."
                    };
                }

                options.FaultInjector?.OnStage(new TransactionFaultContext(
                    txId,
                    TransactionFaultStage.AfterBackupCreated,
                    i,
                    entry.OriginalPath,
                    entry.BackupPath));
            }

            journal = WithStateTransition(journal, TransactionJournalState.BackupsCreated, NowUtc()) with
            {
                Entries = entries.ToArray()
            };
            PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);

            // Final pre-apply concurrency & staged-file integrity verification immediately before transitioning to Applying.
            List<ConcurrentModificationConflict> preApplyConflicts = CheckLiveConcurrency(entries, fullRootDir, options.SymlinkProbe);
            if (preApplyConflicts.Count > 0)
            {
                return AbortForConcurrencyBeforeMutation(
                    txId,
                    journal,
                    entries,
                    createdDirectories,
                    fullJournalDir,
                    fullRootDir,
                    txBackupDir,
                    options.SymlinkProbe,
                    NowUtc(),
                    preApplyConflicts);
            }

            for (int i = 0; i < entries.Length; i++)
            {
                var (stagedSha, stagedLen) = ComputeFileSha256AndLength(entries[i].TempStagedPath);
                if (!string.Equals(stagedSha, entries[i].ExpectedNewSha256, StringComparison.Ordinal)
                    || stagedLen != entries[i].ExpectedNewLength)
                {
                    throw new IOException(
                        $"Staged file '{entries[i].TempStagedPath}' changed unexpectedly before apply (expected {entries[i].ExpectedNewSha256}, found {stagedSha}).");
                }
            }

            // Transition WAL to Applying BEFORE touching file 0.
            journal = WithStateTransition(journal, TransactionJournalState.Applying, NowUtc()) with
            {
                Entries = entries.ToArray()
            };
            PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);

            for (int i = 0; i < entries.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TransactionFileJournalEntry entry = entries[i];

                options.FaultInjector?.OnStage(new TransactionFaultContext(
                    txId,
                    TransactionFaultStage.BeforeReplaceFile,
                    i,
                    entry.OriginalPath,
                    entry.TempStagedPath));

                if (!TryValidatePathForWrite(entry.OriginalPath, fullRootDir, options.SymlinkProbe, out string? applyTargetErr))
                {
                    throw new InvalidDataException($"Target path '{entry.OriginalPath}' failed security validation before replace: {applyTargetErr}");
                }

                if (!TryValidatePathForWrite(entry.TempStagedPath, fullRootDir, options.SymlinkProbe, out string? applyTempErr))
                {
                    throw new InvalidDataException($"Staged temp path '{entry.TempStagedPath}' failed security validation before replace: {applyTempErr}");
                }

                // Re-verify live target hash immediately before atomic replacement to prevent mid-apply concurrent clobbering.
                ConcurrentModificationConflict? midApplyConflict = CheckSingleLiveConcurrency(entry);
                if (midApplyConflict != null)
                {
                    var midConflicts = new List<ConcurrentModificationConflict> { midApplyConflict };
                    string conflictSummary = FormatConcurrencySummary(midConflicts);
                    entries[i] = entry with
                    {
                        StepState = TransactionFileStepState.Failed,
                        StepMessage = midApplyConflict.Reason
                    };

                    RollbackOutcome conflictRollback = ExecuteRollbackCore(
                        journal,
                        entries,
                        fullJournalDir,
                        fullBackupDir,
                        txBackupDir,
                        conflictSummary,
                        options.FaultInjector,
                        options.SymlinkProbe,
                        NowUtc,
                        untouchedExternallyModifiedIndices: new HashSet<int> { i });

                    if (conflictRollback.Success)
                    {
                        return new TransactionResult
                        {
                            TransactionId = txId,
                            Status = TransactionStatus.ConcurrentModificationBlocked,
                            JournalPath = journalPath,
                            FailureReason = conflictSummary,
                            Journal = conflictRollback.FinalJournal,
                            ConcurrencyConflicts = midConflicts.AsReadOnly()
                        };
                    }

                    return new TransactionResult
                    {
                        TransactionId = txId,
                        Status = TransactionStatus.RecoveryRequired,
                        JournalPath = journalPath,
                        BackupTransactionDirectory = Directory.Exists(txBackupDir) ? txBackupDir : null,
                        FailureReason = conflictSummary,
                        Journal = conflictRollback.FinalJournal,
                        ConcurrencyConflicts = midConflicts.AsReadOnly(),
                        ManualRecoveryInstructions = conflictRollback.ManualInstructions
                    };
                }

                // Per-file atomic replacement on same filesystem/directory.
                if (entry.DeleteTarget)
                {
                    // Move the live target to the staged sibling before deleting
                    // it. The verified backup remains the rollback source if the
                    // process stops between these filesystem operations.
                    File.Delete(entry.TempStagedPath);
                    File.Move(entry.OriginalPath, entry.TempStagedPath, overwrite: false);
                    File.Delete(entry.TempStagedPath);
                    if (File.Exists(entry.OriginalPath))
                    {
                        throw new IOException($"Post-delete verification failed for '{entry.OriginalPath}': file still exists.");
                    }
                }
                else if (entry.ExistedBefore)
                {
                    File.Move(entry.TempStagedPath, entry.OriginalPath, overwrite: true);
                }
                else
                {
                    File.Move(entry.TempStagedPath, entry.OriginalPath, overwrite: false);
                }

                var (writtenSha, writtenLen) = entry.DeleteTarget
                    ? (ComputeEmptySha256(), 0L)
                    : ComputeFileSha256AndLength(entry.OriginalPath);
                if (!entry.DeleteTarget
                    && (!string.Equals(writtenSha, entry.ExpectedNewSha256, StringComparison.Ordinal)
                        || writtenLen != entry.ExpectedNewLength))
                {
                    throw new IOException(
                        $"Post-replace SHA-256 verification failed for '{entry.OriginalPath}': expected {entry.ExpectedNewSha256} ({entry.ExpectedNewLength} bytes), found {writtenSha} ({writtenLen} bytes).");
                }

                entries[i] = entry with
                {
                    StepState = TransactionFileStepState.Replaced,
                    StepMessage = entry.DeleteTarget
                        ? "Deleted atomically and verified."
                        : "Replaced atomically and verified."
                };

                journal = journal with
                {
                    UpdatedUtc = NowUtc(),
                    Entries = entries.ToArray()
                };
                PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);

                options.FaultInjector?.OnStage(new TransactionFaultContext(
                    txId,
                    TransactionFaultStage.AfterReplaceFile,
                    i,
                    entry.OriginalPath,
                    entry.BackupPath));
            }

            // Transition WAL to Verifying BEFORE marking committed; run mandatory independent reopen validation.
            journal = WithStateTransition(journal, TransactionJournalState.Verifying, NowUtc()) with
            {
                Entries = entries.ToArray()
            };
            PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);

            options.FaultInjector?.OnStage(new TransactionFaultContext(
                txId,
                TransactionFaultStage.BeforePostApplyVerification,
                -1,
                null,
                journalPath));

            var postApplyFailures = new List<StagedFileVerificationFailure>();
            if (options.RequireIndependentReopenValidation)
            {
                var reopenEntries = entries
                    .Select((entry, index) => (entry, index))
                    .Where(static pair => !pair.entry.DeleteTarget)
                    .ToArray();
                var reopenTargets = new IndependentReopenTarget[reopenEntries.Length];
                for (int i = 0; i < reopenEntries.Length; i++)
                {
                    var entry = reopenEntries[i].entry;
                    reopenTargets[i] = new IndependentReopenTarget(
                        TargetPath: entry.OriginalPath,
                        ExpectedSha256: entry.ExpectedNewSha256,
                        ExpectedLength: entry.ExpectedNewLength,
                        BackupPath: entry.BackupPath,
                        IsCatalogUpdate: false,
                        RequireContainerReopen: true);
                }

                IndependentReopenValidationResult reopenResult = reopenTargets.Length == 0
                    ? new IndependentReopenValidationResult(
                        Passed: true,
                        VerifiedUnityContainers: 0,
                        VerifiedResourceStreams: 0,
                        VerifiedAddressablesCatalogs: 0,
                        VerifiedGenericFiles: 0,
                        Failures: Array.Empty<IndependentReopenFailure>())
                    : await TransactionalWriteJournal
                        .VerifyWrittenTargetsIndependentlyAsync(reopenTargets, strictContainerTypeCheck: true, cancellationToken)
                        .ConfigureAwait(false);

                if (!reopenResult.Passed)
                {
                    foreach (var failure in reopenResult.Failures)
                    {
                        int opIdx = Array.FindIndex(entries, e => string.Equals(e.OriginalPath, failure.TargetPath, SafePathValidator.PathComparison));
                        postApplyFailures.Add(new StagedFileVerificationFailure(
                            OperationIndex: opIdx,
                            TargetPath: failure.TargetPath,
                            StagedFilePath: opIdx >= 0 ? entries[opIdx].TempStagedPath : string.Empty,
                            Reason: failure.Reason,
                            Diagnostics: failure.Diagnostics));
                        if (opIdx >= 0)
                        {
                            entries[opIdx] = entries[opIdx] with
                            {
                                StepState = TransactionFileStepState.Failed,
                                StepMessage = failure.Reason
                            };
                        }
                    }
                }
            }

            if (postApplyFailures.Count == 0 && options.PostApplyVerifier != null)
            {
                IReadOnlyList<TransactionFileJournalEntry> entriesSnapshot = Array.AsReadOnly(entries.ToArray());
                for (int i = 0; i < entries.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var ctx = new PostApplyVerificationContext(
                        TransactionId: txId,
                        OperationIndex: i,
                        TargetPath: entries[i].OriginalPath,
                        WrittenSha256: entries[i].ExpectedNewSha256,
                        WrittenByteLength: entries[i].ExpectedNewLength,
                        OriginalSha256: entries[i].OriginalSha256,
                        BackupPath: entries[i].BackupPath,
                        ExistedBefore: entries[i].ExistedBefore,
                        DeleteTarget: entries[i].DeleteTarget,
                        Label: entries[i].Label,
                        AllEntries: entriesSnapshot);

                    StagedFileVerificationResult verifyRes;
                    try
                    {
                        verifyRes = await options.PostApplyVerifier(ctx, cancellationToken).ConfigureAwait(false)
                            ?? StagedFileVerificationResult.Failed("Post-apply verification callback returned null.");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception verifyEx)
                    {
                        verifyRes = StagedFileVerificationResult.Failed(
                            $"Post-apply verification threw {verifyEx.GetType().Name}: {verifyEx.Message}",
                            new[] { verifyEx.Message });
                    }

                    if (!verifyRes.IsValid)
                    {
                        string reason = string.IsNullOrWhiteSpace(verifyRes.FailureReason)
                            ? "Post-apply independent verification failed."
                            : verifyRes.FailureReason;
                        postApplyFailures.Add(new StagedFileVerificationFailure(
                            OperationIndex: i,
                            TargetPath: entries[i].OriginalPath,
                            StagedFilePath: entries[i].TempStagedPath,
                            Reason: reason,
                            Diagnostics: verifyRes.Diagnostics ?? Array.Empty<string>()));
                        entries[i] = entries[i] with
                        {
                            StepState = TransactionFileStepState.Failed,
                            StepMessage = reason
                        };
                    }
                }
            }

            if (postApplyFailures.Count > 0)
            {
                string verifyFailureSummary = "Independent post-apply verification failed: "
                    + string.Join("; ", postApplyFailures.Select(static f => $"{f.TargetPath}: {f.Reason}"));
                RollbackOutcome verifyRollback = ExecuteRollbackCore(
                    journal,
                    entries,
                    fullJournalDir,
                    fullBackupDir,
                    txBackupDir,
                    verifyFailureSummary,
                    options.FaultInjector,
                    options.SymlinkProbe,
                    NowUtc);

                if (verifyRollback.Success)
                {
                    return new TransactionResult
                    {
                        TransactionId = txId,
                        Status = TransactionStatus.VerificationFailed,
                        JournalPath = journalPath,
                        FailureReason = verifyFailureSummary,
                        Journal = verifyRollback.FinalJournal,
                        VerificationFailures = postApplyFailures.AsReadOnly()
                    };
                }

                return new TransactionResult
                {
                    TransactionId = txId,
                    Status = TransactionStatus.RecoveryRequired,
                    JournalPath = journalPath,
                    BackupTransactionDirectory = Directory.Exists(txBackupDir) ? txBackupDir : null,
                    FailureReason = verifyFailureSummary,
                    Journal = verifyRollback.FinalJournal,
                    VerificationFailures = postApplyFailures.AsReadOnly(),
                    ManualRecoveryInstructions = verifyRollback.ManualInstructions
                };
            }

            // Durable commit point: all target files replaced and independently verified; flush Committed WAL state.
            options.FaultInjector?.OnStage(new TransactionFaultContext(
                txId,
                TransactionFaultStage.BeforeJournalCommitWrite,
                -1,
                null,
                journalPath));

            journal = WithStateTransition(journal, TransactionJournalState.Committed, NowUtc()) with
            {
                Entries = entries.ToArray()
            };
            PersistJournalAtomic(journal, fullJournalDir, options.SymlinkProbe);
        }
        catch (Exception ex)
        {
            bool wasCanceled = ex is OperationCanceledException;
            string failureReason = wasCanceled
                ? "Transaction was canceled during execution."
                : $"{ex.GetType().Name}: {ex.Message}";

            if (!journalCreated)
            {
                CleanupStagedTempFiles(entries, fullRootDir, options.SymlinkProbe);
                CleanupCreatedEmptyDirectories(createdDirectories, fullRootDir);
                TryDeleteBackupSubdirectorySafely(fullBackupDir, txBackupDir, options.SymlinkProbe);
                return new TransactionResult
                {
                    TransactionId = txId,
                    Status = wasCanceled ? TransactionStatus.Canceled : TransactionStatus.RolledBack,
                    FailureReason = failureReason
                };
            }

            // Ensure any directories created prior to failure are visible to rollback cleanup.
            if (createdDirectories.Count > journal.CreatedDirectories.Count)
            {
                journal = journal with { CreatedDirectories = createdDirectories.ToArray() };
            }

            // Explicit rollback and SHA-256 verification of every file back to OriginalSha256.
            RollbackOutcome rollbackOutcome = ExecuteRollbackCore(
                journal,
                entries,
                fullJournalDir,
                fullBackupDir,
                txBackupDir,
                failureReason,
                options.FaultInjector,
                options.SymlinkProbe,
                NowUtc);

            if (rollbackOutcome.Success)
            {
                return new TransactionResult
                {
                    TransactionId = txId,
                    Status = wasCanceled ? TransactionStatus.Canceled : TransactionStatus.RolledBack,
                    JournalPath = journalPath,
                    FailureReason = failureReason,
                    Journal = rollbackOutcome.FinalJournal
                };
            }

            return new TransactionResult
            {
                TransactionId = txId,
                Status = TransactionStatus.RecoveryRequired,
                JournalPath = journalPath,
                BackupTransactionDirectory = Directory.Exists(txBackupDir) ? txBackupDir : null,
                FailureReason = failureReason,
                Journal = rollbackOutcome.FinalJournal,
                ManualRecoveryInstructions = rollbackOutcome.ManualInstructions
            };
        }

        // Post-commit housekeeping runs strictly outside the rollback try/catch so a cleanup or
        // retention-pruning error can NEVER roll back or corrupt an already-committed transaction.
        if (backupsAreTransient && Directory.Exists(txBackupDir))
        {
            try
            {
                if (TryDeleteBackupSubdirectorySafely(fullBackupDir, txBackupDir, options.SymlinkProbe))
                {
                    AssetEditTransactionJournal prunedJournal = journal with
                    {
                        BackupsPruned = true,
                        UpdatedUtc = NowUtc()
                    };
                    PersistJournalAtomic(prunedJournal, fullJournalDir, options.SymlinkProbe);
                    journal = prunedJournal;
                }
            }
            catch
            {
                // Transaction is already durably Committed; leave committed state intact.
            }
        }

        BackupPruneReport? pruneReport = null;
        if (!backupsAreTransient
            && options.AutoPruneBackupsOnCommit
            && (backupPolicy.MaxTotalBackupBytes.HasValue
                || backupPolicy.MaxBackupTransactions.HasValue
                || backupPolicy.MaxBackupAge.HasValue))
        {
            try
            {
                pruneReport = PruneBackups(fullJournalDir, fullBackupDir, backupPolicy, NowUtc());
            }
            catch
            {
                // Transaction is already durably Committed; post-commit auto-pruning is best-effort.
            }
        }

        return new TransactionResult
        {
            TransactionId = txId,
            Status = TransactionStatus.Committed,
            JournalPath = journalPath,
            BackupTransactionDirectory = (!backupsAreTransient && Directory.Exists(txBackupDir)) ? txBackupDir : null,
            Journal = journal,
            PruneReport = pruneReport
        };
    }

    /// <summary>
    /// Synchronously scans <paramref name="journalDirectory"/> and recovers all incomplete transactions.
    /// </summary>
    public static TransactionRecoveryReport RecoverIncompleteTransactions(
        string journalDirectory,
        TransactionRecoveryOptions? options = null)
    {
        return RecoverIncompleteTransactionsAsync(journalDirectory, options, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Scans <paramref name="journalDirectory"/> for incomplete journals
    /// (<see cref="TransactionJournalState.Staged"/>, <see cref="TransactionJournalState.BackupsCreated"/>,
    /// <see cref="TransactionJournalState.Applying"/>, <see cref="TransactionJournalState.RollingBack"/>, or
    /// <see cref="TransactionJournalState.RecoveryRequired"/>), cleans up leftover temporary files,
    /// restores partially applied targets from verified backups, and transitions journals to
    /// <see cref="TransactionJournalState.RolledBack"/> or <see cref="TransactionJournalState.RecoveryRequired"/>.
    /// </summary>
    public static async Task<TransactionRecoveryReport> RecoverIncompleteTransactionsAsync(
        string journalDirectory,
        TransactionRecoveryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(journalDirectory))
        {
            throw new ArgumentException("Journal directory is required.", nameof(journalDirectory));
        }

        string fullJournalDir = NormalizeFullPath(journalDirectory);
        ValidateSafeDirectoryPath(fullJournalDir, "journalDirectory", options?.SymlinkProbe);

        if (!Directory.Exists(fullJournalDir))
        {
            return new TransactionRecoveryReport(
                JournalDirectory: fullJournalDir,
                ScannedJournalCount: 0,
                SkippedTerminalCount: 0,
                RecoveredCount: 0,
                RecoveryRequiredCount: 0,
                CleanedOrphanJournalTempFileCount: 0,
                Entries: Array.Empty<TransactionRecoveryEntry>());
        }

        DateTimeOffset NowUtc() => options?.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

        // Clean up orphan temp files left by an interrupted atomic journal write.
        int cleanedOrphanJournalTemps = 0;
        foreach (string orphanTmp in Directory.EnumerateFiles(fullJournalDir, "*" + JournalFileSuffix + JournalTempToken + "*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryValidatePathForWrite(orphanTmp, fullJournalDir, options?.SymlinkProbe, out _))
            {
                try
                {
                    File.Delete(orphanTmp);
                    cleanedOrphanJournalTemps++;
                }
                catch
                {
                    // Best-effort cleanup of orphan temp journal file.
                }
            }
        }

        string[] journalFiles = Directory.EnumerateFiles(fullJournalDir, "*" + JournalFileSuffix)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();

        int skippedTerminal = 0;
        int recoveredCount = 0;
        int recoveryRequiredCount = 0;
        var reportEntries = new List<TransactionRecoveryEntry>();

        foreach (string discoveredPath in journalFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryValidatePathForWrite(discoveredPath, fullJournalDir, options?.SymlinkProbe, out string? pathErr))
            {
                recoveryRequiredCount++;
                string txStem = ExtractTransactionIdFromJournalFileName(discoveredPath);
                string instr = $"Journal path '{discoveredPath}' failed path safety validation ({pathErr}). Inspect manually before removing or restoring files.";
                reportEntries.Add(new TransactionRecoveryEntry(
                    TransactionId: txStem,
                    JournalFilePath: discoveredPath,
                    InitialState: null,
                    FinalState: TransactionJournalState.RecoveryRequired,
                    RestoredFileCount: 0,
                    DeletedNewFileCount: 0,
                    CleanedTempFileCount: 0,
                    RequiresManualRecovery: true,
                    Summary: instr,
                    ManualRecoveryInstructions: new[] { instr }));
                continue;
            }

            AssetEditTransactionJournal journal;
            try
            {
                journal = ReadJournal(discoveredPath);
            }
            catch (Exception ex)
            {
                recoveryRequiredCount++;
                string txStem = ExtractTransactionIdFromJournalFileName(discoveredPath);
                string instr =
                    $"Transaction journal '{discoveredPath}' is unreadable or corrupted ({ex.Message}). " +
                    "Do not delete associated backup folders until you have manually verified live target SHA-256 hashes against backups.";
                reportEntries.Add(new TransactionRecoveryEntry(
                    TransactionId: txStem,
                    JournalFilePath: discoveredPath,
                    InitialState: null,
                    FinalState: TransactionJournalState.RecoveryRequired,
                    RestoredFileCount: 0,
                    DeletedNewFileCount: 0,
                    CleanedTempFileCount: 0,
                    RequiresManualRecovery: true,
                    Summary: instr,
                    ManualRecoveryInstructions: new[] { instr }));
                continue;
            }

            if (journal.State is TransactionJournalState.Committed or TransactionJournalState.RolledBack)
            {
                skippedTerminal++;
                continue;
            }

            // Always bind persistence to the validated discovered journal path inside JournalDirectory.
            try
            {
                AssetEditTransactionJournal boundJournal = journal with { JournalFilePath = discoveredPath };
                TransactionFileJournalEntry[] entriesCopy = boundJournal.Entries.ToArray();
                string effectiveBackupRoot = string.IsNullOrWhiteSpace(boundJournal.BackupDirectory)
                    ? Path.Combine(fullJournalDir, DefaultBackupsSubdirectoryName)
                    : NormalizeFullPath(boundJournal.BackupDirectory);
                ValidateSafeDirectoryPath(effectiveBackupRoot, nameof(boundJournal.BackupDirectory), options?.SymlinkProbe);
                string txBackupDir = Path.Combine(effectiveBackupRoot, boundJournal.TransactionId);
                if (!TryValidateDirectoryUnderRoot(effectiveBackupRoot, txBackupDir, options?.SymlinkProbe, out string? txBakErr))
                {
                    throw new InvalidDataException($"Journal backup directory '{txBackupDir}' failed path validation: {txBakErr}");
                }

                string reason = string.IsNullOrWhiteSpace(boundJournal.FailureReason)
                    ? $"Recovered incomplete transaction left in state '{boundJournal.State}'."
                    : boundJournal.FailureReason;

                var recoveryFileKeys = new (string Key, bool Exclusive)[entriesCopy.Length];
                for (int k = 0; k < entriesCopy.Length; k++)
                {
                    recoveryFileKeys[k] = (ResourceAccessCoordinator.FileKey(entriesCopy[k].OriginalPath), true);
                }

                RollbackOutcome outcome;
                using (await ResourceAccessCoordinator.Shared.AcquireManyAsync(recoveryFileKeys, cancellationToken).ConfigureAwait(false))
                using (ResourceAccessCoordinator.Shared.PushOwnedKeyScope(recoveryFileKeys.Select(static k => k.Key)))
                {
                    outcome = ExecuteRollbackCore(
                        boundJournal,
                        entriesCopy,
                        fullJournalDir,
                        effectiveBackupRoot,
                        txBackupDir,
                        reason,
                        options?.FaultInjector,
                        options?.SymlinkProbe,
                        NowUtc);
                }

                if (outcome.Success)
                {
                    recoveredCount++;
                    reportEntries.Add(new TransactionRecoveryEntry(
                        TransactionId: boundJournal.TransactionId,
                        JournalFilePath: discoveredPath,
                        InitialState: boundJournal.State,
                        FinalState: TransactionJournalState.RolledBack,
                        RestoredFileCount: outcome.RestoredFileCount,
                        DeletedNewFileCount: outcome.DeletedNewFileCount,
                        CleanedTempFileCount: outcome.CleanedTempFileCount,
                        RequiresManualRecovery: false,
                        Summary: $"Rolled back incomplete transaction '{boundJournal.TransactionId}' from state '{boundJournal.State}'.",
                        ManualRecoveryInstructions: Array.Empty<string>()));
                }
                else
                {
                    recoveryRequiredCount++;
                    reportEntries.Add(new TransactionRecoveryEntry(
                        TransactionId: boundJournal.TransactionId,
                        JournalFilePath: discoveredPath,
                        InitialState: boundJournal.State,
                        FinalState: TransactionJournalState.RecoveryRequired,
                        RestoredFileCount: outcome.RestoredFileCount,
                        DeletedNewFileCount: outcome.DeletedNewFileCount,
                        CleanedTempFileCount: outcome.CleanedTempFileCount,
                        RequiresManualRecovery: true,
                        Summary: $"Manual recovery required for transaction '{boundJournal.TransactionId}': {outcome.ManualInstructions.Count} issue(s) prevented automatic restoration.",
                        ManualRecoveryInstructions: outcome.ManualInstructions));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                recoveryRequiredCount++;
                string instr =
                    $"[{journal.TransactionId}] Automatic recovery failed for journal '{discoveredPath}' ({ex.GetType().Name}: {ex.Message}). " +
                    $"Backup directory recorded in journal: '{journal.BackupDirectory}'. Inspect live files and backups manually before removing any files.";
                reportEntries.Add(new TransactionRecoveryEntry(
                    TransactionId: journal.TransactionId,
                    JournalFilePath: discoveredPath,
                    InitialState: journal.State,
                    FinalState: TransactionJournalState.RecoveryRequired,
                    RestoredFileCount: 0,
                    DeletedNewFileCount: 0,
                    CleanedTempFileCount: 0,
                    RequiresManualRecovery: true,
                    Summary: instr,
                    ManualRecoveryInstructions: new[] { instr }));
            }
        }

        return new TransactionRecoveryReport(
            JournalDirectory: fullJournalDir,
            ScannedJournalCount: journalFiles.Length,
            SkippedTerminalCount: skippedTerminal,
            RecoveredCount: recoveredCount,
            RecoveryRequiredCount: recoveryRequiredCount,
            CleanedOrphanJournalTempFileCount: cleanedOrphanJournalTemps,
            Entries: reportEntries.AsReadOnly());
    }

    /// <summary>
    /// Enforces <see cref="TransactionBackupPolicy"/> retention limits (<see cref="TransactionBackupPolicy.MaxBackupAge"/>,
    /// <see cref="TransactionBackupPolicy.MaxBackupTransactions"/>, and <see cref="TransactionBackupPolicy.MaxTotalBackupBytes"/>)
    /// over committed/rolled-back backups while strictly protecting all backups referenced by incomplete or unreadable journals.
    /// </summary>
    public static BackupPruneReport PruneBackups(
        string journalDirectory,
        string backupDirectory,
        TransactionBackupPolicy policy,
        DateTimeOffset? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(journalDirectory))
        {
            throw new ArgumentException("Journal directory is required.", nameof(journalDirectory));
        }

        if (string.IsNullOrWhiteSpace(backupDirectory))
        {
            throw new ArgumentException("Backup directory is required.", nameof(backupDirectory));
        }

        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();

        string fullJournalDir = NormalizeFullPath(journalDirectory);
        string fullBackupDir = NormalizeFullPath(backupDirectory);
        ValidateSafeDirectoryPath(fullJournalDir, nameof(journalDirectory), symlinkProbe: null);
        ValidateSafeDirectoryPath(fullBackupDir, nameof(backupDirectory), symlinkProbe: null);

        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        var warnings = new List<string>();
        var protectedTxIds = new HashSet<string>(SafePathValidator.PathComparer);
        var terminalJournals = new Dictionary<string, (string JournalPath, AssetEditTransactionJournal Journal)>(SafePathValidator.PathComparer);

        if (Directory.Exists(fullJournalDir))
        {
            foreach (string journalPath in Directory.EnumerateFiles(fullJournalDir, "*" + JournalFileSuffix))
            {
                string stemId = ExtractTransactionIdFromJournalFileName(journalPath);
                try
                {
                    AssetEditTransactionJournal j = ReadJournal(journalPath);
                    if (j.State is TransactionJournalState.Committed or TransactionJournalState.RolledBack)
                    {
                        terminalJournals[j.TransactionId] = (journalPath, j);
                    }
                    else
                    {
                        // Non-terminal / incomplete / RecoveryRequired journals are strictly protected.
                        protectedTxIds.Add(j.TransactionId);
                        if (!string.Equals(stemId, j.TransactionId, SafePathValidator.PathComparison))
                        {
                            protectedTxIds.Add(stemId);
                        }

                        if (j.Entries != null)
                        {
                            foreach (TransactionFileJournalEntry entry in j.Entries)
                            {
                                if (TryExtractImmediateChildFolderName(fullBackupDir, entry.BackupPath, out string? referencedFolder))
                                {
                                    protectedTxIds.Add(referencedFolder);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Fail closed: protect backups associated with unreadable/corrupt journals.
                    protectedTxIds.Add(stemId);
                    warnings.Add($"Protected backup for unreadable journal '{journalPath}': {ex.Message}");
                }
            }
        }

        if (!Directory.Exists(fullBackupDir))
        {
            return new BackupPruneReport(
                BackupDirectory: fullBackupDir,
                PrunedTransactionCount: 0,
                RetainedTransactionCount: 0,
                ProtectedTransactionCount: protectedTxIds.Count,
                ReclaimedBytes: 0,
                RetainedBytes: 0,
                ProtectedBytes: 0,
                PrunedTransactionIds: Array.Empty<string>(),
                RetainedTransactionIds: Array.Empty<string>(),
                ProtectedTransactionIds: protectedTxIds.OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
                Warnings: warnings.AsReadOnly());
        }

        var protectedBackups = new List<BackupFolderInfo>();
        var eligibleBackups = new List<BackupFolderInfo>();

        foreach (string subDir in Directory.EnumerateDirectories(fullBackupDir))
        {
            string txId = Path.GetFileName(subDir);
            if (string.IsNullOrWhiteSpace(txId))
            {
                continue;
            }

            if (!TryValidateDirectoryUnderRoot(fullBackupDir, subDir, symlinkProbe: null, out string? dirErr))
            {
                warnings.Add($"Skipped unsafe backup subdirectory '{subDir}': {dirErr}");
                continue;
            }

            long sizeBytes = ComputeDirectoryTotalBytes(subDir);
            if (protectedTxIds.Contains(txId))
            {
                protectedBackups.Add(new BackupFolderInfo(txId, subDir, sizeBytes, now, null, null));
                continue;
            }

            if (terminalJournals.TryGetValue(txId, out var terminal))
            {
                eligibleBackups.Add(new BackupFolderInfo(
                    TransactionId: txId,
                    DirectoryPath: subDir,
                    TotalBytes: sizeBytes,
                    TimestampUtc: terminal.Journal.UpdatedUtc,
                    JournalPath: terminal.JournalPath,
                    Journal: terminal.Journal));
            }
            else
            {
                // Fail closed: never delete unrecognized/untracked backup folders without a terminal journal.
                protectedBackups.Add(new BackupFolderInfo(txId, subDir, sizeBytes, now, null, null));
                warnings.Add($"Protected backup directory '{txId}' because no terminal journal was found.");
            }
        }

        // Order eligible backups oldest-first deterministically.
        eligibleBackups.Sort((a, b) =>
        {
            int cmp = a.TimestampUtc.CompareTo(b.TimestampUtc);
            if (cmp != 0)
            {
                return cmp;
            }

            DateTimeOffset aCreated = a.Journal?.CreatedUtc ?? a.TimestampUtc;
            DateTimeOffset bCreated = b.Journal?.CreatedUtc ?? b.TimestampUtc;
            cmp = aCreated.CompareTo(bCreated);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.TransactionId, b.TransactionId);
        });

        long protectedBytes = protectedBackups.Sum(static b => b.TotalBytes);
        long remainingEligibleBytes = eligibleBackups.Sum(static b => b.TotalBytes);
        int remainingEligibleCount = eligibleBackups.Count;
        var toPrune = new HashSet<string>(SafePathValidator.PathComparer);

        // 1. Age limit.
        if (policy.MaxBackupAge.HasValue)
        {
            foreach (BackupFolderInfo candidate in eligibleBackups)
            {
                TimeSpan age = now - candidate.TimestampUtc;
                if (age > policy.MaxBackupAge.Value && toPrune.Add(candidate.TransactionId))
                {
                    remainingEligibleCount--;
                    remainingEligibleBytes -= candidate.TotalBytes;
                }
            }
        }

        // 2. Transaction count limit.
        if (policy.MaxBackupTransactions.HasValue)
        {
            foreach (BackupFolderInfo candidate in eligibleBackups)
            {
                if (remainingEligibleCount <= policy.MaxBackupTransactions.Value)
                {
                    break;
                }

                if (toPrune.Add(candidate.TransactionId))
                {
                    remainingEligibleCount--;
                    remainingEligibleBytes -= candidate.TotalBytes;
                }
            }
        }

        // 3. Total backup bytes limit (counts total disk footprint including protected backups,
        // while strictly refusing to prune any protected backup).
        if (policy.MaxTotalBackupBytes.HasValue)
        {
            foreach (BackupFolderInfo candidate in eligibleBackups)
            {
                if (protectedBytes + remainingEligibleBytes <= policy.MaxTotalBackupBytes.Value)
                {
                    break;
                }

                if (toPrune.Add(candidate.TransactionId))
                {
                    remainingEligibleCount--;
                    remainingEligibleBytes -= candidate.TotalBytes;
                }
            }
        }

        var prunedIds = new List<string>();
        var retainedIds = new List<string>();
        long reclaimedBytes = 0;
        long retainedBytes = 0;

        foreach (BackupFolderInfo candidate in eligibleBackups)
        {
            if (toPrune.Contains(candidate.TransactionId))
            {
                if (TryDeleteBackupSubdirectorySafely(fullBackupDir, candidate.DirectoryPath, symlinkProbe: null))
                {
                    prunedIds.Add(candidate.TransactionId);
                    reclaimedBytes += candidate.TotalBytes;

                    if (candidate.JournalPath != null && candidate.Journal != null && File.Exists(candidate.JournalPath))
                    {
                        try
                        {
                            AssetEditTransactionJournal updated = candidate.Journal with
                            {
                                JournalFilePath = candidate.JournalPath,
                                BackupsPruned = true
                            };
                            PersistJournalAtomic(updated, fullJournalDir, symlinkProbe: null);
                        }
                        catch (Exception ex)
                        {
                            warnings.Add($"Deleted backup '{candidate.TransactionId}', but could not update journal flag: {ex.Message}");
                        }
                    }
                }
                else
                {
                    warnings.Add($"Failed to delete backup directory '{candidate.DirectoryPath}'.");
                    retainedIds.Add(candidate.TransactionId);
                    retainedBytes += candidate.TotalBytes;
                }
            }
            else
            {
                retainedIds.Add(candidate.TransactionId);
                retainedBytes += candidate.TotalBytes;
            }
        }

        return new BackupPruneReport(
            BackupDirectory: fullBackupDir,
            PrunedTransactionCount: prunedIds.Count,
            RetainedTransactionCount: retainedIds.Count,
            ProtectedTransactionCount: protectedBackups.Count,
            ReclaimedBytes: reclaimedBytes,
            RetainedBytes: retainedBytes,
            ProtectedBytes: protectedBytes,
            PrunedTransactionIds: prunedIds.AsReadOnly(),
            RetainedTransactionIds: retainedIds.AsReadOnly(),
            ProtectedTransactionIds: protectedBackups.Select(static b => b.TransactionId).OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
            Warnings: warnings.AsReadOnly());
    }

    /// <summary>
    /// Independent pre-commit verifier callback that opens a staged Unity container (<c>.assets</c>,
    /// <c>.unity3d</c>, or UnityFS bundle) through a brand-new <see cref="AssetsManager"/> instance and
    /// confirms zero parse errors and non-empty valid structure before any live target is touched.
    /// Companion resource streams (<c>.resS</c>/<c>.resource</c>) staged alongside a container in the same
    /// transaction are validated against stream offset/size bounds declared by the companion container.
    /// </summary>
    public static async Task<StagedFileVerificationResult> VerifyStagedUnityContainer(
        StagedFileVerificationContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(context.StagedFilePath))
        {
            return StagedFileVerificationResult.Failed($"Staged file does not exist: '{context.StagedFilePath}'.");
        }

        if (IsCompanionResourceFileName(context.TargetPath))
        {
            return await VerifyStagedCompanionResourceAsync(context, cancellationToken).ConfigureAwait(false);
        }

        return await VerifyStagedUnityContainerCoreAsync(
            context.StagedFilePath,
            context.TargetPath,
            context.AllStagedFiles,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Independently opens a staged Unity container file (<c>.assets</c> or bundle) via a brand-new
    /// <see cref="AssetsManager"/> and confirms zero parse failures and non-empty valid structure.
    /// </summary>
    public static Task<StagedFileVerificationResult> VerifyStagedUnityContainerAsync(
        string stagedFilePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stagedFilePath))
        {
            return Task.FromResult(StagedFileVerificationResult.Failed("Staged file path is required."));
        }

        return VerifyStagedUnityContainerCoreAsync(
            stagedFilePath,
            targetPath: stagedFilePath,
            allStagedFiles: Array.Empty<StagedFileEntrySnapshot>(),
            cancellationToken);
    }

    private static async Task<StagedFileVerificationResult> VerifyStagedCompanionResourceAsync(
        StagedFileVerificationContext context,
        CancellationToken cancellationToken)
    {
        var fi = new FileInfo(context.StagedFilePath);
        if (!fi.Exists || fi.Length <= 0)
        {
            return StagedFileVerificationResult.Failed(
                $"Staged companion resource '{Path.GetFileName(context.TargetPath)}' is missing or empty.");
        }

        string? targetDir = Path.GetDirectoryName(context.TargetPath);
        string resourceName = Path.GetFileName(context.TargetPath);
        var companionContainers = context.AllStagedFiles
            .Where(s => !IsCompanionResourceFileName(s.TargetPath)
                && string.Equals(Path.GetDirectoryName(s.TargetPath), targetDir, SafePathValidator.PathComparison))
            .ToArray();

        if (companionContainers.Length == 0)
        {
            return StagedFileVerificationResult.Failed(
                $"'{resourceName}' is a raw resource stream rather than a Unity serialized container and has no companion staged container in this transaction.");
        }

        var diagnostics = new List<string>();
        foreach (StagedFileEntrySnapshot container in companionContainers)
        {
            StagedFileVerificationResult containerCheck = await VerifyStagedUnityContainerCoreAsync(
                container.StagedFilePath,
                container.TargetPath,
                context.AllStagedFiles,
                cancellationToken).ConfigureAwait(false);
            if (!containerCheck.IsValid)
            {
                return StagedFileVerificationResult.Failed(
                    $"Companion container '{Path.GetFileName(container.TargetPath)}' failed verification while validating '{resourceName}': {containerCheck.FailureReason}",
                    containerCheck.Diagnostics);
            }

            diagnostics.Add($"Validated companion stream bounds against '{Path.GetFileName(container.TargetPath)}' ({fi.Length} bytes).");
        }

        return StagedFileVerificationResult.Passed(
            loadedSerializedFileCount: 0,
            loadedObjectCount: 0,
            diagnostics: diagnostics.AsReadOnly());
    }

    private static async Task<StagedFileVerificationResult> VerifyStagedUnityContainerCoreAsync(
        string stagedFilePath,
        string targetPath,
        IReadOnlyList<StagedFileEntrySnapshot> allStagedFiles,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(stagedFilePath))
        {
            return StagedFileVerificationResult.Failed($"Staged file not found: '{stagedFilePath}'.");
        }

        var fileInfo = new FileInfo(stagedFilePath);
        if (fileInfo.Length <= 0)
        {
            return StagedFileVerificationResult.Failed($"Staged Unity container '{stagedFilePath}' is empty (0 bytes).");
        }

        // Pre-probe binary signature via an isolated FileReader to reject raw/unrecognized blobs up front.
        try
        {
            using var probe = new FileReader(stagedFilePath);
            if (probe.FileType == FileType.ResourceFile)
            {
                return StagedFileVerificationResult.Failed(
                    $"Staged file '{Path.GetFileName(targetPath)}' does not carry a recognized Unity bundle or serialized asset header.");
            }
        }
        catch (Exception ex)
        {
            return StagedFileVerificationResult.Failed(
                $"Failed to probe staged Unity container '{Path.GetFileName(targetPath)}': {ex.Message}",
                new[] { ex.Message });
        }

        var manager = new AssetsManager
        {
            AutoLoadCatalogDependencies = false,
            AutoLoadExternalDependencies = false,
            LazyLoading = false,
            ReportInputFailures = false,
            DecompressionCache = null,
            InstanceLogger = new DummyLogger()
        };

        try
        {
            string? targetDir = Path.GetDirectoryName(targetPath);
            var stagedCompanionLengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            // Pre-register any companion .resS/.resource files staged in the same transaction directory so
            // independent AssetsManager reads resolve streamed objects against the staged sidecar payloads.
            for (int i = 0; i < allStagedFiles.Count; i++)
            {
                StagedFileEntrySnapshot staged = allStagedFiles[i];
                if (!IsCompanionResourceFileName(staged.TargetPath))
                {
                    continue;
                }

                if (!string.Equals(Path.GetDirectoryName(staged.TargetPath), targetDir, SafePathValidator.PathComparison))
                {
                    continue;
                }

                if (!File.Exists(staged.StagedFilePath))
                {
                    continue;
                }

                string fileName = Path.GetFileName(staged.TargetPath);
                string fullTargetNormalized = Path.GetFullPath(staged.TargetPath);
                string posixTarget = fullTargetNormalized.Replace('\\', '/');
                var reader = new FileReader(staged.StagedFilePath);
                manager.RegisterResourceFileReader(reader, fileName, fullTargetNormalized, posixTarget);
                stagedCompanionLengths[fileName] = staged.StagedByteLength;
            }

            AssetOperationResult<int> loadResult = await manager.LoadFilesWithResultAsync(
                new[] { stagedFilePath },
                cancellationToken).ConfigureAwait(false);

            var diagnosticMessages = loadResult.Diagnostics
                .Select(static d => $"[{d.Severity}:{d.Code}] {d.Message}")
                .ToList();

            if (!loadResult.IsSuccess || loadResult.HasErrors)
            {
                string errSummary = loadResult.Diagnostics
                    .Where(static d => d.Severity == AssetDiagnosticSeverity.Error)
                    .Select(static d => d.Message)
                    .FirstOrDefault()
                    ?? $"Independent load returned status {loadResult.Status}.";
                return StagedFileVerificationResult.Failed(errSummary, diagnosticMessages.AsReadOnly());
            }

            int serializedFileCount = manager.assetsFileList.Count;
            if (serializedFileCount == 0)
            {
                return StagedFileVerificationResult.Failed(
                    $"Staged file '{Path.GetFileName(targetPath)}' produced zero serialized Unity files.",
                    diagnosticMessages.AsReadOnly());
            }

            int totalObjects = 0;
            foreach (SerializedFile sf in manager.assetsFileList)
            {
                totalObjects += sf.Objects.Count;

                // Verify streamed resource offsets against any companion staged .resS/.resource files.
                if (stagedCompanionLengths.Count > 0)
                {
                    foreach (Object obj in sf.Objects)
                    {
                        if (obj is Texture2D tex && tex.m_StreamData != null && tex.m_StreamData.size > 0 && !string.IsNullOrEmpty(tex.m_StreamData.path))
                        {
                            if (!ValidateStreamedBounds(tex.m_StreamData.path, tex.m_StreamData.offset, tex.m_StreamData.size, stagedCompanionLengths, out string? boundsErr))
                            {
                                return StagedFileVerificationResult.Failed(boundsErr!, diagnosticMessages.AsReadOnly());
                            }
                        }
                        else if (obj is Mesh mesh && mesh.m_StreamData != null && mesh.m_StreamData.size > 0 && !string.IsNullOrEmpty(mesh.m_StreamData.path))
                        {
                            if (!ValidateStreamedBounds(mesh.m_StreamData.path, mesh.m_StreamData.offset, mesh.m_StreamData.size, stagedCompanionLengths, out string? boundsErr))
                            {
                                return StagedFileVerificationResult.Failed(boundsErr!, diagnosticMessages.AsReadOnly());
                            }
                        }
                        else if (obj is AudioClip clip && !string.IsNullOrEmpty(clip.m_Source) && clip.m_Size > 0)
                        {
                            if (!ValidateStreamedBounds(clip.m_Source, clip.m_Offset, clip.m_Size, stagedCompanionLengths, out string? boundsErr))
                            {
                                return StagedFileVerificationResult.Failed(boundsErr!, diagnosticMessages.AsReadOnly());
                            }
                        }
                    }
                }
            }

            if (totalObjects <= 0)
            {
                return StagedFileVerificationResult.Failed(
                    $"Staged Unity container '{Path.GetFileName(targetPath)}' contains zero objects.",
                    diagnosticMessages.AsReadOnly());
            }

            return StagedFileVerificationResult.Passed(
                loadedSerializedFileCount: serializedFileCount,
                loadedObjectCount: totalObjects,
                diagnostics: diagnosticMessages.AsReadOnly());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return StagedFileVerificationResult.Failed(
                $"Independent Unity read-back failed for '{Path.GetFileName(targetPath)}': {ex.Message}",
                new[] { ex.Message });
        }
        finally
        {
            // Release all file handles and concurrency gates cleanly without resetting global static reader flags.
            manager.Dispose(resetSharedState: false);
        }
    }

    private static bool ValidateStreamedBounds(
        string resourcePath,
        long offset,
        long size,
        Dictionary<string, long> stagedCompanionLengths,
        out string? error)
    {
        error = null;
        string normalized = resourcePath.Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string fileName = Path.GetFileName(normalized);
        if (!stagedCompanionLengths.TryGetValue(fileName, out long stagedLength))
        {
            return true;
        }

        if (offset < 0 || size < 0 || offset > stagedLength || size > stagedLength - offset)
        {
            error = $"Streamed resource reference '{fileName}' (offset={offset}, size={size}) exceeds staged companion file length ({stagedLength} bytes).";
            return false;
        }

        return true;
    }

    private static bool IsCompanionResourceFileName(string path)
    {
        string fileName = Path.GetFileName(path);
        return fileName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
    }

    private static TransactionResult AbortForConcurrencyBeforeMutation(
        string txId,
        AssetEditTransactionJournal journal,
        TransactionFileJournalEntry[] entries,
        List<string> createdDirectories,
        string fullJournalDir,
        string? fullRootDir,
        string txBackupDir,
        Func<string, SymlinkProbeResult>? symlinkProbe,
        DateTimeOffset nowUtc,
        List<ConcurrentModificationConflict> conflicts)
    {
        CleanupStagedTempFiles(entries, fullRootDir, symlinkProbe);
        CleanupCreatedEmptyDirectories(createdDirectories, fullRootDir);

        string summary = FormatConcurrencySummary(conflicts);
        AssetEditTransactionJournal rolledBack = WithStateTransition(journal, TransactionJournalState.RolledBack, nowUtc) with
        {
            BackupsPruned = true,
            FailureReason = summary,
            Entries = entries.ToArray()
        };
        PersistJournalAtomic(rolledBack, fullJournalDir, symlinkProbe);

        TryDeleteBackupSubdirectorySafely(rolledBack.BackupDirectory, txBackupDir, symlinkProbe);

        return new TransactionResult
        {
            TransactionId = txId,
            Status = TransactionStatus.ConcurrentModificationBlocked,
            JournalPath = rolledBack.JournalFilePath,
            FailureReason = summary,
            Journal = rolledBack,
            ConcurrencyConflicts = conflicts.AsReadOnly()
        };
    }

    private static ConcurrentModificationConflict? CheckSingleLiveConcurrency(TransactionFileJournalEntry entry)
    {
        FileFingerprint live = CaptureFileFingerprint(entry.OriginalPath);
        if (entry.ExistedBefore)
        {
            if (!live.Exists)
            {
                return new ConcurrentModificationConflict(
                    TargetPath: entry.OriginalPath,
                    ExpectedOriginalSha256: entry.OriginalSha256,
                    ActualSha256: null,
                    Reason: "Target file was removed concurrently before commit.");
            }

            if (!string.Equals(live.Sha256, entry.OriginalSha256, StringComparison.Ordinal)
                || live.Length != entry.OriginalLength)
            {
                return new ConcurrentModificationConflict(
                    TargetPath: entry.OriginalPath,
                    ExpectedOriginalSha256: entry.OriginalSha256,
                    ActualSha256: live.Sha256,
                    Reason: "Target file was modified concurrently on disk before commit.");
            }
        }
        else if (live.Exists)
        {
            return new ConcurrentModificationConflict(
                TargetPath: entry.OriginalPath,
                ExpectedOriginalSha256: null,
                ActualSha256: live.Sha256,
                Reason: "Target file was created concurrently on disk before commit.");
        }

        return null;
    }

    private static List<ConcurrentModificationConflict> CheckLiveConcurrency(
        TransactionFileJournalEntry[] entries,
        string? fullRootDir,
        Func<string, SymlinkProbeResult>? symlinkProbe)
    {
        var conflicts = new List<ConcurrentModificationConflict>();
        for (int i = 0; i < entries.Length; i++)
        {
            TransactionFileJournalEntry entry = entries[i];
            if (!TryValidatePathForWrite(entry.OriginalPath, fullRootDir, symlinkProbe, out string? pathErr))
            {
                throw new InvalidDataException($"Target path '{entry.OriginalPath}' failed security validation: {pathErr}");
            }

            ConcurrentModificationConflict? conflict = CheckSingleLiveConcurrency(entry);
            if (conflict != null)
            {
                conflicts.Add(conflict);
            }
        }

        return conflicts;
    }

    private static RollbackOutcome ExecuteRollbackCore(
        AssetEditTransactionJournal journal,
        TransactionFileJournalEntry[] entries,
        string fullJournalDir,
        string fullBackupDir,
        string txBackupDir,
        string failureReason,
        ITransactionFaultInjector? faultInjector,
        Func<string, SymlinkProbeResult>? symlinkProbe,
        Func<DateTimeOffset> nowUtc,
        HashSet<int>? untouchedExternallyModifiedIndices = null)
    {
        string? rootDir = string.IsNullOrWhiteSpace(journal.RootDirectory) ? null : journal.RootDirectory;
        TransactionJournalState initialState = journal.State;

        // Snapshot staged temp existence BEFORE cleanup so new-file rollback can distinguish
        // unapplied targets from potentially replaced targets after a hard crash.
        bool[] tempExistedBeforeCleanup = new bool[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            tempExistedBeforeCleanup[i] = !string.IsNullOrWhiteSpace(entries[i].TempStagedPath)
                && File.Exists(entries[i].TempStagedPath);
        }

        // Persist RollingBack transition before mutating targets back to original state.
        AssetEditTransactionJournal current = WithStateTransition(journal, TransactionJournalState.RollingBack, nowUtc()) with
        {
            FailureReason = failureReason,
            Entries = entries.ToArray()
        };
        Exception? rollingBackPersistError = TryPersistJournalAtomicBestEffort(current, fullJournalDir, symlinkProbe);

        int cleanedTemps = CleanupStagedTempFiles(entries, rootDir, symlinkProbe);
        cleanedTemps += CleanupLeftoverRestoreTempFiles(entries, journal.TransactionId, rootDir, symlinkProbe);

        var manualInstructions = new List<string>();
        int restoredCount = 0;
        int deletedNewCount = 0;

        for (int i = entries.Length - 1; i >= 0; i--)
        {
            TransactionFileJournalEntry entry = entries[i];
            if (untouchedExternallyModifiedIndices != null && untouchedExternallyModifiedIndices.Contains(i))
            {
                // This target was modified externally before our transaction replaced it; never clobber it with backup or delete it.
                continue;
            }

            try
            {
                faultInjector?.OnStage(new TransactionFaultContext(
                    journal.TransactionId,
                    TransactionFaultStage.DuringRollback,
                    i,
                    entry.OriginalPath,
                    entry.BackupPath));

                if (!TryValidatePathForWrite(entry.OriginalPath, rootDir, symlinkProbe, out string? targetErr))
                {
                    string instr =
                        $"[{journal.TransactionId}] Refused to restore target '{entry.OriginalPath}' because path validation failed ({targetErr}). " +
                        $"Expected original SHA-256: {entry.OriginalSha256 ?? "<none>"}. Preserved backup: '{entry.BackupPath ?? "<none>"}'.";
                    manualInstructions.Add(instr);
                    entries[i] = entry with { StepState = TransactionFileStepState.Failed, StepMessage = targetErr };
                    continue;
                }

                if (entry.ExistedBefore)
                {
                    if (string.IsNullOrWhiteSpace(entry.OriginalSha256))
                    {
                        string instr =
                            $"[{journal.TransactionId}] Cannot verify or restore '{entry.OriginalPath}': " +
                            $"journal entry is missing OriginalSha256. Preserved backup: '{entry.BackupPath ?? "<none>"}'.";
                        manualInstructions.Add(instr);
                        entries[i] = entry with { StepState = TransactionFileStepState.Failed, StepMessage = "Missing OriginalSha256 in journal." };
                        continue;
                    }

                    FileFingerprint live = CaptureFileFingerprint(entry.OriginalPath);
                    if (live.Exists
                        && string.Equals(live.Sha256, entry.OriginalSha256, StringComparison.Ordinal)
                        && live.Length == entry.OriginalLength)
                    {
                        entries[i] = entry with
                        {
                            StepState = TransactionFileStepState.Restored,
                            StepMessage = "Live target already matches exact original SHA-256."
                        };
                        continue;
                    }

                    string liveStateDescription = live.Exists
                        ? $"present on disk (SHA-256={live.Sha256}, {live.Length} bytes)"
                        : "missing from disk";

                    if (string.IsNullOrWhiteSpace(entry.BackupPath))
                    {
                        string instr =
                            $"[{journal.TransactionId}] Cannot restore '{entry.OriginalPath}' ({liveStateDescription}): " +
                            $"journal has no backup path recorded. Expected original SHA-256: {entry.OriginalSha256} ({entry.OriginalLength} bytes). " +
                            "Manually restore the original file from source media and verify its SHA-256.";
                        manualInstructions.Add(instr);
                        entries[i] = entry with { StepState = TransactionFileStepState.Failed, StepMessage = "Backup path missing in journal." };
                        continue;
                    }

                    if (!TryValidatePathForWrite(entry.BackupPath, fullBackupDir, symlinkProbe, out string? bakErr))
                    {
                        string instr =
                            $"[{journal.TransactionId}] Refused to read backup '{entry.BackupPath}' for '{entry.OriginalPath}' ({liveStateDescription}) " +
                            $"because backup path validation failed ({bakErr}). Expected original SHA-256: {entry.OriginalSha256} ({entry.OriginalLength} bytes).";
                        manualInstructions.Add(instr);
                        entries[i] = entry with { StepState = TransactionFileStepState.Failed, StepMessage = bakErr };
                        continue;
                    }

                    if (!File.Exists(entry.BackupPath))
                    {
                        string instr =
                            $"[{journal.TransactionId}] Required backup file is MISSING at '{entry.BackupPath}' while restoring '{entry.OriginalPath}' ({liveStateDescription}). " +
                            $"Expected original SHA-256: {entry.OriginalSha256} ({entry.OriginalLength} bytes). " +
                            "Do not overwrite the target blindly; restore the original file manually from an external backup or original build and confirm the SHA-256 matches.";
                        manualInstructions.Add(instr);
                        entries[i] = entry with { StepState = TransactionFileStepState.Failed, StepMessage = "Backup file missing." };
                        continue;
                    }

                    var (backupSha, backupLen) = ComputeFileSha256AndLength(entry.BackupPath);
                    if (!string.Equals(backupSha, entry.OriginalSha256, StringComparison.Ordinal)
                        || backupLen != entry.OriginalLength)
                    {
                        string instr =
                            $"[{journal.TransactionId}] Backup file '{entry.BackupPath}' for '{entry.OriginalPath}' ({liveStateDescription}) is CORRUPTED: " +
                            $"expected SHA-256 {entry.OriginalSha256} ({entry.OriginalLength} bytes), found SHA-256 {backupSha} ({backupLen} bytes). " +
                            "Refused to overwrite live target with corrupted backup; restore manually from a clean source and verify SHA-256.";
                        manualInstructions.Add(instr);
                        entries[i] = entry with { StepState = TransactionFileStepState.Failed, StepMessage = "Backup hash mismatch." };
                        continue;
                    }

                    // Restore atomically through a flushed sibling temp file in the target directory.
                    string? parentDir = Path.GetDirectoryName(entry.OriginalPath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    string restoreTempPath = $"{entry.OriginalPath}{RestoreTempMarker}{journal.TransactionId}.{Guid.NewGuid().ToString("N")[..8]}";
                    if (!TryValidatePathForWrite(restoreTempPath, rootDir, symlinkProbe, out string? restoreTempErr))
                    {
                        throw new InvalidDataException($"Restore temp path '{restoreTempPath}' failed security validation: {restoreTempErr}");
                    }

                    try
                    {
                        CopyFileToNewPathFlushed(entry.BackupPath, restoreTempPath);
                        var (stagedRestoreSha, stagedRestoreLen) = ComputeFileSha256AndLength(restoreTempPath);
                        if (!string.Equals(stagedRestoreSha, entry.OriginalSha256, StringComparison.Ordinal)
                            || stagedRestoreLen != entry.OriginalLength)
                        {
                            throw new IOException($"Staged restore verification failed for '{entry.OriginalPath}'.");
                        }

                        File.Move(restoreTempPath, entry.OriginalPath, overwrite: true);
                    }
                    finally
                    {
                        TryDeleteFileBestEffort(restoreTempPath);
                    }

                    var (restoredSha, restoredLen) = ComputeFileSha256AndLength(entry.OriginalPath);
                    if (!string.Equals(restoredSha, entry.OriginalSha256, StringComparison.Ordinal)
                        || restoredLen != entry.OriginalLength)
                    {
                        string instr =
                            $"[{journal.TransactionId}] Post-restore hash verification failed for '{entry.OriginalPath}': " +
                            $"expected SHA-256 {entry.OriginalSha256} ({entry.OriginalLength} bytes), found {restoredSha} ({restoredLen} bytes). " +
                            $"Verified backup remains preserved at '{entry.BackupPath}'.";
                        manualInstructions.Add(instr);
                        entries[i] = entry with { StepState = TransactionFileStepState.Failed, StepMessage = "Post-restore hash mismatch." };
                        continue;
                    }

                    entries[i] = entry with
                    {
                        StepState = TransactionFileStepState.Restored,
                        StepMessage = "Restored from verified backup and hash-confirmed."
                    };
                    restoredCount++;
                }
                else
                {
                    // File did not exist before the transaction: only delete it if it matches the payload
                    // staged/written by this transaction so we never clobber an unrelated external file.
                    if (File.Exists(entry.OriginalPath))
                    {
                        FileFingerprint live = CaptureFileFingerprint(entry.OriginalPath);
                        bool matchesStagedPayload = !string.IsNullOrEmpty(entry.ExpectedNewSha256)
                            && string.Equals(live.Sha256, entry.ExpectedNewSha256, StringComparison.Ordinal)
                            && live.Length == entry.ExpectedNewLength;

                        if (matchesStagedPayload)
                        {
                            File.Delete(entry.OriginalPath);
                            deletedNewCount++;
                            entries[i] = entry with
                            {
                                StepState = TransactionFileStepState.Restored,
                                StepMessage = "Removed newly created file during rollback."
                            };
                        }
                        else if (entry.StepState == TransactionFileStepState.Replaced
                            || (initialState is TransactionJournalState.Applying or TransactionJournalState.Verifying or TransactionJournalState.RollingBack or TransactionJournalState.RecoveryRequired
                                && !tempExistedBeforeCleanup[i]))
                        {
                            string instr =
                                $"[{journal.TransactionId}] Target file '{entry.OriginalPath}' (marked as newly created) exists on disk with unexpected content " +
                                $"(expected staged SHA-256 {entry.ExpectedNewSha256}, found {live.Sha256 ?? "<missing>"}). " +
                                "Refused to delete the file automatically; inspect and remove or keep it manually.";
                            manualInstructions.Add(instr);
                            entries[i] = entry with
                            {
                                StepState = TransactionFileStepState.Failed,
                                StepMessage = "Newly created file has unexpected content during rollback."
                            };
                            continue;
                        }
                        else
                        {
                            entries[i] = entry with
                            {
                                StepState = TransactionFileStepState.Restored,
                                StepMessage = "Live file existed independently before apply; left untouched."
                            };
                        }
                    }
                    else
                    {
                        entries[i] = entry with
                        {
                            StepState = TransactionFileStepState.Restored,
                            StepMessage = "New file was not present on disk."
                        };
                    }
                }
            }
            catch (Exception rollbackEx)
            {
                string instr =
                    $"[{journal.TransactionId}] Rollback error while restoring '{entry.OriginalPath}': {rollbackEx.GetType().Name}: {rollbackEx.Message}. " +
                    $"Expected original SHA-256: {entry.OriginalSha256 ?? "<new file - delete>"} ({entry.OriginalLength} bytes). " +
                    $"Preserved backup: '{entry.BackupPath ?? "<none>"}'.";
                manualInstructions.Add(instr);
                entries[i] = entry with
                {
                    StepState = TransactionFileStepState.Failed,
                    StepMessage = rollbackEx.Message
                };
            }
        }

        if (manualInstructions.Count == 0)
        {
            CleanupCreatedEmptyDirectories(journal.CreatedDirectories, rootDir);

            AssetEditTransactionJournal rolledBack = WithStateTransition(current, TransactionJournalState.RolledBack, nowUtc()) with
            {
                BackupsPruned = true,
                ManualRecoveryInstructions = Array.Empty<string>(),
                Entries = entries.ToArray()
            };

            try
            {
                PersistJournalAtomic(rolledBack, fullJournalDir, symlinkProbe);
            }
            catch (Exception persistEx)
            {
                string instr =
                    $"[{journal.TransactionId}] Live targets were restored to original SHA-256, but persisting final RolledBack journal at '{rolledBack.JournalFilePath}' failed " +
                    $"({persistEx.GetType().Name}: {persistEx.Message}). Backups remain preserved at '{txBackupDir}' until journal persistence succeeds.";
                manualInstructions.Add(instr);

                AssetEditTransactionJournal persistFailed = WithStateTransition(current, TransactionJournalState.RecoveryRequired, nowUtc()) with
                {
                    BackupsPruned = false,
                    ManualRecoveryInstructions = manualInstructions.AsReadOnly(),
                    Entries = entries.ToArray()
                };
                return new RollbackOutcome(
                    Success: false,
                    FinalJournal: persistFailed,
                    RestoredFileCount: restoredCount,
                    DeletedNewFileCount: deletedNewCount,
                    CleanedTempFileCount: cleanedTemps,
                    ManualInstructions: manualInstructions.AsReadOnly());
            }

            // Only delete backup folder AFTER RolledBack is durably flushed on disk and all originals are verified.
            TryDeleteBackupSubdirectorySafely(fullBackupDir, txBackupDir, symlinkProbe);

            return new RollbackOutcome(
                Success: true,
                FinalJournal: rolledBack,
                RestoredFileCount: restoredCount,
                DeletedNewFileCount: deletedNewCount,
                CleanedTempFileCount: cleanedTemps,
                ManualInstructions: Array.Empty<string>());
        }

        // Preserve backup folder untouched whenever manual recovery is required!
        if (rollingBackPersistError != null)
        {
            var persistDiag = DiagnosticExceptionClassifier.Classify(
                rollingBackPersistError,
                AssetOperationStage.Write,
                filePath: fullJournalDir,
                isRecoveryOperation: true);
            manualInstructions.Add(
                $"[{persistDiag.Code}] Failed to persist RollingBack journal state in '{fullJournalDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(rollingBackPersistError)}");
        }

        AssetEditTransactionJournal recoveryRequired = WithStateTransition(current, TransactionJournalState.RecoveryRequired, nowUtc()) with
        {
            BackupsPruned = false,
            ManualRecoveryInstructions = manualInstructions.AsReadOnly(),
            Entries = entries.ToArray()
        };
        Exception? recoveryPersistError = TryPersistJournalAtomicBestEffort(recoveryRequired, fullJournalDir, symlinkProbe);
        if (recoveryPersistError != null)
        {
            var persistDiag = DiagnosticExceptionClassifier.Classify(
                recoveryPersistError,
                AssetOperationStage.Write,
                filePath: fullJournalDir,
                isRecoveryOperation: true);
            manualInstructions.Add(
                $"[{persistDiag.Code}] Failed to persist RecoveryRequired journal state in '{fullJournalDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(recoveryPersistError)}");
            recoveryRequired = recoveryRequired with
            {
                ManualRecoveryInstructions = manualInstructions.AsReadOnly()
            };
        }

        return new RollbackOutcome(
            Success: false,
            FinalJournal: recoveryRequired,
            RestoredFileCount: restoredCount,
            DeletedNewFileCount: deletedNewCount,
            CleanedTempFileCount: cleanedTemps,
            ManualInstructions: manualInstructions.AsReadOnly());
    }

    private static string? CopyAndVerifyBackupFile(
        string sourceTargetPath,
        string destinationBackupPath,
        string fullBackupDir,
        Func<string, SymlinkProbeResult>? symlinkProbe,
        string expectedOriginalSha256,
        long expectedOriginalLength,
        out bool sourceChangedDuringCopy)
    {
        sourceChangedDuringCopy = false;
        string tempBackupPath = $"{destinationBackupPath}{JournalTempToken}{Guid.NewGuid().ToString("N")[..8]}";
        if (!TryValidatePathForWrite(tempBackupPath, fullBackupDir, symlinkProbe, out string? tempErr))
        {
            throw new InvalidDataException($"Temporary backup path '{tempBackupPath}' failed security validation: {tempErr}");
        }

        try
        {
            var (copiedSha, copiedLen) = CopyFileToNewPathFlushed(sourceTargetPath, tempBackupPath);
            if (!string.Equals(copiedSha, expectedOriginalSha256, StringComparison.Ordinal)
                || copiedLen != expectedOriginalLength)
            {
                sourceChangedDuringCopy = true;
                return copiedSha;
            }

            File.Move(tempBackupPath, destinationBackupPath, overwrite: false);

            var (verifiedSha, verifiedLen) = ComputeFileSha256AndLength(destinationBackupPath);
            if (!string.Equals(verifiedSha, expectedOriginalSha256, StringComparison.Ordinal)
                || verifiedLen != expectedOriginalLength)
            {
                throw new IOException(
                    $"Post-write backup verification failed for '{destinationBackupPath}': expected {expectedOriginalSha256} ({expectedOriginalLength} bytes), found {verifiedSha} ({verifiedLen} bytes).");
            }

            return verifiedSha;
        }
        finally
        {
            TryDeleteFileBestEffort(tempBackupPath);
        }
    }

    private static (string Sha256, long Length) CopyFileToNewPathFlushed(string sourcePath, string destinationPath)
    {
        using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.SequentialScan);
        using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            destination.Write(buffer, 0, read);
            hasher.AppendData(buffer, 0, read);
            total += read;
        }

        destination.Flush(flushToDisk: true);
        return (Convert.ToHexStringLower(hasher.GetHashAndReset()), total);
    }

    private static void PersistJournalAtomic(
        AssetEditTransactionJournal journal,
        string fullJournalDir,
        Func<string, SymlinkProbeResult>? symlinkProbe)
    {
        Directory.CreateDirectory(fullJournalDir);
        string journalPath = journal.JournalFilePath;
        if (!TryValidatePathForWrite(journalPath, fullJournalDir, symlinkProbe, out string? journalErr))
        {
            throw new InvalidDataException($"Journal file path '{journalPath}' failed security validation: {journalErr}");
        }

        string tempPath = $"{journalPath}{JournalTempToken}{Guid.NewGuid().ToString("N")[..12]}";
        if (!TryValidatePathForWrite(tempPath, fullJournalDir, symlinkProbe, out string? tempErr))
        {
            throw new InvalidDataException($"Journal temp path '{tempPath}' failed security validation: {tempErr}");
        }

        byte[] bytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(journal, JournalJsonOptions));

        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16384,
                FileOptions.SequentialScan))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, journalPath, overwrite: true);
        }
        finally
        {
            TryDeleteFileBestEffort(tempPath);
        }
    }

    private static Exception? TryPersistJournalAtomicBestEffort(
        AssetEditTransactionJournal journal,
        string fullJournalDir,
        Func<string, SymlinkProbeResult>? symlinkProbe)
    {
        try
        {
            PersistJournalAtomic(journal, fullJournalDir, symlinkProbe);
            return null;
        }
        catch (Exception ex)
        {
            var classified = DiagnosticExceptionClassifier.Classify(
                ex,
                AssetOperationStage.Write,
                filePath: fullJournalDir,
                isRecoveryOperation: true);
            Logger.Error(
                $"[{classified.Code}] Failed to persist edit transaction journal '{journal.TransactionId}' during recovery ({journal.State}) in '{fullJournalDir}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}",
                ex);
            return ex;
        }
    }

    private static int CleanupStagedTempFiles(
        IReadOnlyList<TransactionFileJournalEntry> entries,
        string? rootDir,
        Func<string, SymlinkProbeResult>? symlinkProbe)
    {
        int cleaned = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            string tempPath = entries[i].TempStagedPath;
            if (string.IsNullOrWhiteSpace(tempPath))
            {
                continue;
            }

            if (!TryValidatePathForWrite(tempPath, rootDir, symlinkProbe, out _))
            {
                continue;
            }

            if (TryDeleteFileBestEffort(tempPath))
            {
                cleaned++;
            }
        }

        return cleaned;
    }

    private static int CleanupLeftoverRestoreTempFiles(
        IReadOnlyList<TransactionFileJournalEntry> entries,
        string txId,
        string? rootDir,
        Func<string, SymlinkProbeResult>? symlinkProbe)
    {
        int cleaned = 0;
        var scannedDirs = new HashSet<string>(SafePathValidator.PathComparer);
        string pattern = $"*{RestoreTempMarker}{txId}*";

        for (int i = 0; i < entries.Count; i++)
        {
            string? dir = Path.GetDirectoryName(entries[i].OriginalPath);
            if (string.IsNullOrEmpty(dir) || !scannedDirs.Add(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (string restoreTmp in Directory.EnumerateFiles(dir, pattern))
                {
                    if (TryValidatePathForWrite(restoreTmp, rootDir, symlinkProbe, out _)
                        && TryDeleteFileBestEffort(restoreTmp))
                    {
                        cleaned++;
                    }
                }
            }
            catch
            {
                // Best-effort cleanup of restore temp files.
            }
        }

        return cleaned;
    }

    private static void EnsureParentDirectoriesTracked(
        string targetParentDir,
        string? fullRootDir,
        List<string> createdDirectories)
    {
        string normalizedParent = NormalizeFullPath(targetParentDir);
        if (Directory.Exists(normalizedParent))
        {
            return;
        }

        var missingChain = new Stack<string>();
        string? cursor = normalizedParent;
        while (!string.IsNullOrEmpty(cursor) && !Directory.Exists(cursor))
        {
            if (fullRootDir != null
                && !SafePathValidator.IsPathWithinRoot(fullRootDir, cursor, allowEqualToRoot: false))
            {
                break;
            }

            missingChain.Push(cursor);
            string? parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, SafePathValidator.PathComparison))
            {
                break;
            }

            cursor = NormalizeFullPath(parent);
        }

        Directory.CreateDirectory(normalizedParent);
        while (missingChain.Count > 0)
        {
            string dir = missingChain.Pop();
            if (!createdDirectories.Contains(dir, SafePathValidator.PathComparer))
            {
                createdDirectories.Add(dir);
            }
        }
    }

    private static void CleanupCreatedEmptyDirectories(IReadOnlyList<string> createdDirectories, string? fullRootDir)
    {
        if (createdDirectories.Count == 0)
        {
            return;
        }

        foreach (string dir in createdDirectories.OrderByDescending(static d => d.Length))
        {
            try
            {
                if (fullRootDir != null
                    && !SafePathValidator.IsPathWithinRoot(fullRootDir, dir, allowEqualToRoot: false))
                {
                    continue;
                }

                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                }
            }
            catch
            {
                // Best-effort cleanup of empty newly created directories.
            }
        }
    }

    private static bool TryDeleteBackupSubdirectorySafely(
        string fullBackupRoot,
        string txBackupDir,
        Func<string, SymlinkProbeResult>? symlinkProbe)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullBackupRoot) || string.IsNullOrWhiteSpace(txBackupDir))
            {
                return false;
            }

            if (!TryValidateDirectoryUnderRoot(fullBackupRoot, txBackupDir, symlinkProbe, out _))
            {
                return false;
            }

            if (!Directory.Exists(txBackupDir))
            {
                return true;
            }

            Directory.Delete(txBackupDir, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDeleteFileBestEffort(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                return true;
            }
        }
        catch
        {
            // Best-effort deletion.
        }

        return false;
    }

    private static (string Sha256, long Length) ComputeFileSha256AndLength(string filePath)
    {
        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            total += read;
        }

        return (Convert.ToHexStringLower(hasher.GetHashAndReset()), total);
    }

    private static string ComputeEmptySha256() =>
        Convert.ToHexStringLower(SHA256.HashData(Array.Empty<byte>()));

    private static long ComputeDirectoryTotalBytes(string directoryPath)
    {
        long total = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directoryPath));

        while (pending.Count > 0)
        {
            DirectoryInfo current = pending.Pop();
            try
            {
                if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0 || current.LinkTarget != null)
                {
                    continue;
                }

                foreach (FileSystemInfo entry in current.EnumerateFileSystemInfos())
                {
                    try
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget != null)
                        {
                            continue;
                        }

                        if (entry is DirectoryInfo subDir)
                        {
                            pending.Push(subDir);
                        }
                        else if (entry is FileInfo file)
                        {
                            total += file.Length;
                        }
                    }
                    catch
                    {
                        // Ignore transient entry access issues during size accounting.
                    }
                }
            }
            catch
            {
                // Ignore transient directory access issues during size accounting.
            }
        }

        return total;
    }

    private static string? ValidateDirectoryOption(
        string? directoryPath,
        string optionName,
        Func<string, SymlinkProbeResult>? symlinkProbe,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            errors.Add($"{optionName} is required.");
            return null;
        }

        if (ContainsControlCharacters(directoryPath))
        {
            errors.Add($"{optionName} cannot contain NUL or control characters.");
            return null;
        }

        string fullDir;
        try
        {
            fullDir = NormalizeFullPath(directoryPath);
            ValidateSafeDirectoryPath(fullDir, optionName, symlinkProbe);
            return fullDir;
        }
        catch (Exception ex)
        {
            errors.Add($"{optionName} '{directoryPath}' is invalid: {ex.Message}");
            return null;
        }
    }

    private static void ValidateSafeDirectoryPath(
        string fullDirectoryPath,
        string paramName,
        Func<string, SymlinkProbeResult>? symlinkProbe)
    {
        if (string.IsNullOrWhiteSpace(fullDirectoryPath) || ContainsControlCharacters(fullDirectoryPath))
        {
            throw new InvalidDataException($"{paramName} is empty or contains disallowed control characters.");
        }

        string? fileName = Path.GetFileName(fullDirectoryPath);
        if (!string.IsNullOrEmpty(fileName) && SafePathValidator.IsWindowsReservedDeviceName(fileName))
        {
            throw new InvalidDataException($"{paramName} '{fullDirectoryPath}' targets reserved Windows device name '{fileName}'.");
        }

        if (symlinkProbe != null)
        {
            SymlinkProbeResult probe = symlinkProbe(fullDirectoryPath);
            if (probe.ResolutionFailed || probe.IsLink)
            {
                throw new InvalidDataException($"Refusing to use symbolic link directory for {paramName}: '{fullDirectoryPath}'.");
            }
        }
        else if (!string.IsNullOrEmpty(fileName))
        {
            // ValidateWritableOutputFilePath also probes directory symlinks/junctions at the leaf.
            SafePathValidator.ValidateWritableOutputFilePath(fullDirectoryPath);
        }
    }

    private static bool TryValidatePathForWrite(
        string candidatePath,
        string? rootDirectory,
        Func<string, SymlinkProbeResult>? symlinkProbe,
        out string? error)
    {
        error = null;
        try
        {
            SafePathValidator.ValidateWritableOutputFilePath(candidatePath);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        if (rootDirectory != null)
        {
            if (!SafePathValidator.TryValidateTargetWithinRoot(
                    rootDirectory,
                    candidatePath,
                    out error,
                    linkProbe: symlinkProbe,
                    allowEqualToRoot: false))
            {
                return false;
            }
        }

        if (symlinkProbe != null)
        {
            SymlinkProbeResult probe = symlinkProbe(NormalizeFullPath(candidatePath));
            if (probe.ResolutionFailed || probe.IsLink)
            {
                error = $"Refusing to write through symbolic link destination '{candidatePath}'.";
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateDirectoryUnderRoot(
        string rootDirectory,
        string candidateDirectory,
        Func<string, SymlinkProbeResult>? symlinkProbe,
        out string? error)
    {
        error = null;
        try
        {
            ValidateSafeDirectoryPath(candidateDirectory, nameof(candidateDirectory), symlinkProbe);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        return SafePathValidator.TryValidateTargetWithinRoot(
            rootDirectory,
            candidateDirectory,
            out error,
            linkProbe: symlinkProbe,
            allowEqualToRoot: false);
    }

    private static bool TryNormalizeSha256(string input, out string? normalized)
    {
        normalized = null;
        string trimmed = input.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char ch = trimmed[i];
            bool isHex = (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'f')
                || (ch >= 'A' && ch <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        normalized = trimmed.ToLowerInvariant();
        return true;
    }

    private static string CreateTransactionId(DateTimeOffset utcNow)
    {
        string timestamp = utcNow.ToUniversalTime().ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
        string nonce = Guid.NewGuid().ToString("N")[..12];
        return $"{timestamp}-{nonce}";
    }

    private static string ExtractTransactionIdFromJournalFileName(string journalPath)
    {
        string fileName = Path.GetFileName(journalPath);
        if (fileName.EndsWith(JournalFileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return fileName[..^JournalFileSuffix.Length];
        }

        return fileName;
    }

    private static bool TryExtractImmediateChildFolderName(
        string fullBackupRoot,
        string? backupFilePath,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? childFolderName)
    {
        childFolderName = null;
        if (string.IsNullOrWhiteSpace(backupFilePath) || ContainsControlCharacters(backupFilePath))
        {
            return false;
        }

        try
        {
            string fullPath = NormalizeFullPath(backupFilePath);
            if (!SafePathValidator.IsPathWithinRoot(fullBackupRoot, fullPath, allowEqualToRoot: false))
            {
                return false;
            }

            string prefix = fullBackupRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullBackupRoot
                : fullBackupRoot + Path.DirectorySeparatorChar;
            string relative = fullPath[prefix.Length..];
            int sepIdx = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            if (sepIdx <= 0)
            {
                return false;
            }

            childFolderName = relative[..sepIdx];
            return !string.IsNullOrWhiteSpace(childFolderName);
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeFileNameForBackup(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "file";
        }

        var sb = new StringBuilder(fileName.Length);
        for (int i = 0; i < fileName.Length; i++)
        {
            char ch = fileName[i];
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        string sanitized = sb.ToString().Trim('.');
        if (string.IsNullOrWhiteSpace(sanitized) || SafePathValidator.IsWindowsReservedDeviceName(sanitized))
        {
            return "file";
        }

        return sanitized.Length > 80 ? sanitized[..80] : sanitized;
    }

    private static string NormalizeFullPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, SafePathValidator.PathComparison))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool ContainsControlCharacters(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch < 0x20 || ch == 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    private static AssetEditTransactionJournal WithStateTransition(
        AssetEditTransactionJournal journal,
        TransactionJournalState nextState,
        DateTimeOffset timestampUtc)
    {
        var existing = journal.StateHistory ?? Array.Empty<TransactionJournalState>();
        TransactionJournalState[] updatedHistory;
        if (existing.Count == 0 || existing[existing.Count - 1] != nextState)
        {
            updatedHistory = new TransactionJournalState[existing.Count + 1];
            for (int i = 0; i < existing.Count; i++)
            {
                updatedHistory[i] = existing[i];
            }
            updatedHistory[existing.Count] = nextState;
        }
        else
        {
            updatedHistory = existing.ToArray();
        }

        return journal with
        {
            State = nextState,
            UpdatedUtc = timestampUtc,
            StateHistory = updatedHistory
        };
    }

    private static string FormatConcurrencySummary(IReadOnlyList<ConcurrentModificationConflict> conflicts)
    {
        return "Concurrent modification detected before commit: "
            + string.Join("; ", conflicts.Select(static c =>
                $"{c.TargetPath} (expected={c.ExpectedOriginalSha256 ?? "<absent>"}, actual={c.ActualSha256 ?? "<absent>"})"));
    }

    private sealed record PlannedOperation(
        int Index,
        FileEditOperation Operation,
        string FullTargetPath,
        string TempStagedPath,
        string BackupPath,
        string? ExplicitExpectedOriginalSha256);

    private sealed record BackupFolderInfo(
        string TransactionId,
        string DirectoryPath,
        long TotalBytes,
        DateTimeOffset TimestampUtc,
        string? JournalPath,
        AssetEditTransactionJournal? Journal);

    private sealed record RollbackOutcome(
        bool Success,
        AssetEditTransactionJournal FinalJournal,
        int RestoredFileCount,
        int DeletedNewFileCount,
        int CleanedTempFileCount,
        IReadOnlyList<string> ManualInstructions);
}
