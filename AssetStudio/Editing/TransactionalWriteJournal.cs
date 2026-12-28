#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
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

public enum WriteJournalState
{
    Preparing,
    Staged,
    Applying,
    Verifying,
    Committed,
    RollingBack,
    RolledBack,
    RecoveryRequired
}

public sealed record WriteJournalTransition(
    WriteJournalState FromState,
    WriteJournalState ToState,
    DateTimeOffset TimestampUtc,
    string? Note = null);

public sealed record WriteJournalFileRecord
{
    public int Index { get; init; }
    public string TargetPath { get; init; } = string.Empty;
    public string StagedTempPath { get; init; } = string.Empty;
    public string? BackupPath { get; init; }
    public bool ExistedBefore { get; init; }
    public string? SourcePreSha256 { get; init; }
    public long SourcePreLength { get; init; }
    public string? ExpectedNewSha256 { get; init; }
    public long ExpectedNewLength { get; init; }
    public bool Applied { get; init; }
    public string? Label { get; init; }
}

public sealed record WriteJournalRecord
{
    public int SchemaVersion { get; init; } = TransactionalWriteJournal.CurrentSchemaVersion;
    public string TransactionId { get; init; } = string.Empty;
    public WriteJournalState State { get; init; } = WriteJournalState.Preparing;
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
    public string JournalFilePath { get; init; } = string.Empty;
    public string? RootDirectory { get; init; }
    public string BackupDirectory { get; init; } = string.Empty;
    public string? FailureReason { get; init; }
    public IReadOnlyList<string> CreatedDirectories { get; init; } = Array.Empty<string>();
    public IReadOnlyList<WriteJournalFileRecord> Files { get; init; } = Array.Empty<WriteJournalFileRecord>();
    public IReadOnlyList<WriteJournalTransition> Transitions { get; init; } = Array.Empty<WriteJournalTransition>();
    public IReadOnlyList<string> ManualRecoveryInstructions { get; init; } = Array.Empty<string>();
}

public sealed record WriteJournalPreHashMismatch(
    string TargetPath,
    string? ExpectedPreSha256,
    string? ActualSha256,
    string Reason);

public sealed record WriteJournalRecoveryEntry(
    string TransactionId,
    string JournalFilePath,
    WriteJournalState? InitialState,
    WriteJournalState FinalState,
    int RestoredFileCount,
    int DeletedNewFileCount,
    int CleanedTempFileCount,
    bool RequiresManualRecovery,
    string Summary,
    IReadOnlyList<string> ManualRecoveryInstructions);

public sealed record WriteJournalRecoveryReport(
    string JournalDirectory,
    int ScannedJournalCount,
    int SkippedTerminalCount,
    int RecoveredCount,
    int RecoveryRequiredCount,
    int CleanedOrphanTempCount,
    IReadOnlyList<WriteJournalRecoveryEntry> Entries)
{
    public bool HasManualRecoveryRequired => RecoveryRequiredCount > 0;
}

public sealed record IndependentReopenFailure(
    string TargetPath,
    string Reason,
    IReadOnlyList<string> Diagnostics);

public sealed record IndependentReopenValidationResult(
    bool Passed,
    int VerifiedUnityContainers,
    int VerifiedResourceStreams,
    int VerifiedAddressablesCatalogs,
    int VerifiedGenericFiles,
    IReadOnlyList<IndependentReopenFailure> Failures)
{
    public string FailureSummary => string.Join("; ", Failures.Select(static f => $"{Path.GetFileName(f.TargetPath)}: {f.Reason}"));
}

/// <summary>
/// Persistent JSON write-ahead journal for multi-file container and mod package writes.
/// Tracks source SHA-256 pre-hashes, backup paths, staged temp paths, target paths, and explicit
/// state transitions (Preparing -> Staged -> Applying -> Verifying -> Committed / RolledBack),
/// with deterministic crash recovery and shared independent reopen verification.
/// </summary>
public static class TransactionalWriteJournal
{
    public const int CurrentSchemaVersion = 1;
    public const string JournalFileSuffix = ".wal.json";
    private const string JournalTempToken = ".tmp.";
    private const string RestoreTempMarker = ".as-wal-restore.";
    private const int StreamingBufferSize = 128 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static WriteJournalRecord BeginPreparing(
        string journalDirectory,
        string backupDirectory,
        IReadOnlyList<WriteJournalFileRecord> files,
        string? rootDirectory = null,
        string? transactionId = null,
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
        ArgumentNullException.ThrowIfNull(files);

        string fullJournalDir = Path.GetFullPath(journalDirectory);
        string fullBackupDir = Path.GetFullPath(backupDirectory);
        string? fullRootDir = string.IsNullOrWhiteSpace(rootDirectory) ? null : Path.GetFullPath(rootDirectory);

        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        string txId = string.IsNullOrWhiteSpace(transactionId)
            ? $"{now.ToUniversalTime():yyyyMMddTHHmmssfffZ}-{Guid.NewGuid().ToString("N")[..12]}"
            : transactionId.Trim();

        ValidateTransactionId(txId);
        string journalPath = Path.Combine(fullJournalDir, txId + JournalFileSuffix);

        var record = new WriteJournalRecord
        {
            SchemaVersion = CurrentSchemaVersion,
            TransactionId = txId,
            State = WriteJournalState.Preparing,
            CreatedUtc = now,
            UpdatedUtc = now,
            JournalFilePath = journalPath,
            RootDirectory = fullRootDir,
            BackupDirectory = fullBackupDir,
            Files = files.ToArray(),
            Transitions = Array.Empty<WriteJournalTransition>(),
            CreatedDirectories = Array.Empty<string>(),
            ManualRecoveryInstructions = Array.Empty<string>()
        };

        PersistAtomic(record, fullJournalDir);
        return record;
    }

    public static WriteJournalRecord Transition(
        WriteJournalRecord current,
        WriteJournalState nextState,
        IReadOnlyList<WriteJournalFileRecord>? updatedFiles = null,
        IReadOnlyList<string>? createdDirectories = null,
        string? failureReason = null,
        IReadOnlyList<string>? manualRecoveryInstructions = null,
        string? note = null,
        DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (!IsValidTransition(current.State, nextState))
        {
            throw new InvalidOperationException(
                $"Invalid write-ahead journal state transition from '{current.State}' to '{nextState}' for transaction '{current.TransactionId}'.");
        }

        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        var transitions = new List<WriteJournalTransition>(current.Transitions.Count + 1);
        transitions.AddRange(current.Transitions);
        if (current.State != nextState || !string.IsNullOrWhiteSpace(note))
        {
            transitions.Add(new WriteJournalTransition(current.State, nextState, now, note));
        }

        var updated = current with
        {
            State = nextState,
            UpdatedUtc = now,
            Files = updatedFiles != null ? updatedFiles.ToArray() : current.Files,
            CreatedDirectories = createdDirectories != null ? createdDirectories.ToArray() : current.CreatedDirectories,
            FailureReason = failureReason ?? current.FailureReason,
            ManualRecoveryInstructions = manualRecoveryInstructions != null ? manualRecoveryInstructions.ToArray() : current.ManualRecoveryInstructions,
            Transitions = transitions.ToArray()
        };

        string fullJournalDir = Path.GetDirectoryName(Path.GetFullPath(updated.JournalFilePath))
            ?? throw new InvalidDataException($"Invalid journal file path '{updated.JournalFilePath}'.");
        PersistAtomic(updated, fullJournalDir);
        return updated;
    }

    public static WriteJournalRecord Read(string journalFilePath)
    {
        if (string.IsNullOrWhiteSpace(journalFilePath))
        {
            throw new ArgumentException("Journal file path is required.", nameof(journalFilePath));
        }

        string fullPath = Path.GetFullPath(journalFilePath);
        byte[] bytes = File.ReadAllBytes(fullPath);
        WriteJournalRecord? record = JsonSerializer.Deserialize<WriteJournalRecord>(bytes, JsonOptions);
        if (record == null)
        {
            throw new InvalidDataException($"Write-ahead journal '{fullPath}' deserialized to null.");
        }
        if (record.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported write-ahead journal schema version {record.SchemaVersion} in '{fullPath}' (expected {CurrentSchemaVersion}).");
        }

        ValidateTransactionId(record.TransactionId);
        if (record.Files == null || record.CreatedDirectories == null || record.Transitions == null || record.ManualRecoveryInstructions == null)
        {
            throw new InvalidDataException($"Write-ahead journal '{fullPath}' has missing required collections.");
        }

        return record with { JournalFilePath = fullPath };
    }

    public static IReadOnlyList<WriteJournalPreHashMismatch> VerifySourcePreHashes(WriteJournalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var mismatches = new List<WriteJournalPreHashMismatch>();

        foreach (var file in record.Files)
        {
            if (file.ExistedBefore)
            {
                if (!File.Exists(file.TargetPath))
                {
                    mismatches.Add(new WriteJournalPreHashMismatch(
                        file.TargetPath,
                        file.SourcePreSha256,
                        null,
                        "Target file was removed concurrently before apply."));
                    continue;
                }

                var (actualSha, actualLen) = ComputeFileSha256AndLength(file.TargetPath);
                if (!string.Equals(actualSha, file.SourcePreSha256, StringComparison.Ordinal)
                    || actualLen != file.SourcePreLength)
                {
                    mismatches.Add(new WriteJournalPreHashMismatch(
                        file.TargetPath,
                        file.SourcePreSha256,
                        actualSha,
                        "Target file was modified concurrently on disk before apply."));
                }
            }
            else if (File.Exists(file.TargetPath))
            {
                var (actualSha, _) = ComputeFileSha256AndLength(file.TargetPath);
                mismatches.Add(new WriteJournalPreHashMismatch(
                    file.TargetPath,
                    null,
                    actualSha,
                    "Target file was created concurrently on disk before apply."));
            }
        }

        return mismatches.AsReadOnly();
    }

    public static WriteJournalRecoveryReport RecoverPendingTransactions(
        string journalDirectory,
        DateTimeOffset? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(journalDirectory))
        {
            throw new ArgumentException("Journal directory is required.", nameof(journalDirectory));
        }

        string fullJournalDir = Path.GetFullPath(journalDirectory);
        if (!Directory.Exists(fullJournalDir))
        {
            return new WriteJournalRecoveryReport(
                JournalDirectory: fullJournalDir,
                ScannedJournalCount: 0,
                SkippedTerminalCount: 0,
                RecoveredCount: 0,
                RecoveryRequiredCount: 0,
                CleanedOrphanTempCount: 0,
                Entries: Array.Empty<WriteJournalRecoveryEntry>());
        }

        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        int cleanedOrphans = 0;
        foreach (string orphan in Directory.EnumerateFiles(fullJournalDir, "*" + JournalFileSuffix + JournalTempToken + "*"))
        {
            if (TryDeleteQuietly(orphan))
            {
                cleanedOrphans++;
            }
        }

        string[] walFiles = Directory.EnumerateFiles(fullJournalDir, "*" + JournalFileSuffix)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();

        int scanned = walFiles.Length;
        int skippedTerminal = 0;
        int recovered = 0;
        int recoveryRequired = 0;
        var entries = new List<WriteJournalRecoveryEntry>();

        foreach (string journalPath in walFiles)
        {
            WriteJournalRecord record;
            try
            {
                record = Read(journalPath);
            }
            catch (Exception ex)
            {
                recoveryRequired++;
                string stem = Path.GetFileName(journalPath);
                if (stem.EndsWith(JournalFileSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^JournalFileSuffix.Length];
                }
                string msg = $"Write-ahead journal '{journalPath}' is unreadable or corrupted ({ex.Message}). Preserve associated backups until verified manually.";
                entries.Add(new WriteJournalRecoveryEntry(
                    TransactionId: stem,
                    JournalFilePath: journalPath,
                    InitialState: null,
                    FinalState: WriteJournalState.RecoveryRequired,
                    RestoredFileCount: 0,
                    DeletedNewFileCount: 0,
                    CleanedTempFileCount: 0,
                    RequiresManualRecovery: true,
                    Summary: msg,
                    ManualRecoveryInstructions: new[] { msg }));
                continue;
            }

            if (record.State is WriteJournalState.Committed or WriteJournalState.RolledBack)
            {
                skippedTerminal++;
                continue;
            }

            var outcome = RollbackJournalRecord(record, fullJournalDir, now);
            entries.Add(outcome);
            if (outcome.RequiresManualRecovery)
            {
                recoveryRequired++;
            }
            else
            {
                recovered++;
            }
        }

        // Also recover any pending AssetEditTransaction (*.txjournal.json) journals in the same directory.
        string[] txJournalFiles = Directory.EnumerateFiles(fullJournalDir, "*" + AssetEditTransaction.JournalFileSuffix)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        if (txJournalFiles.Length > 0
            || Directory.EnumerateFiles(fullJournalDir, "*" + AssetEditTransaction.JournalFileSuffix + JournalTempToken + "*").Any())
        {
            TransactionRecoveryReport txReport = AssetEditTransaction.RecoverIncompleteTransactions(
                fullJournalDir,
                new TransactionRecoveryOptions { Clock = () => now });

            scanned += txReport.ScannedJournalCount;
            skippedTerminal += txReport.SkippedTerminalCount;
            recovered += txReport.RecoveredCount;
            recoveryRequired += txReport.RecoveryRequiredCount;
            cleanedOrphans += txReport.CleanedOrphanJournalTempFileCount;

            foreach (var txEntry in txReport.Entries)
            {
                entries.Add(new WriteJournalRecoveryEntry(
                    TransactionId: txEntry.TransactionId,
                    JournalFilePath: txEntry.JournalFilePath,
                    InitialState: txEntry.InitialState.HasValue ? MapFromTransactionState(txEntry.InitialState.Value) : null,
                    FinalState: MapFromTransactionState(txEntry.FinalState),
                    RestoredFileCount: txEntry.RestoredFileCount,
                    DeletedNewFileCount: txEntry.DeletedNewFileCount,
                    CleanedTempFileCount: txEntry.CleanedTempFileCount,
                    RequiresManualRecovery: txEntry.RequiresManualRecovery,
                    Summary: txEntry.Summary ?? string.Empty,
                    ManualRecoveryInstructions: txEntry.ManualRecoveryInstructions));
            }
        }

        return new WriteJournalRecoveryReport(
            JournalDirectory: fullJournalDir,
            ScannedJournalCount: scanned,
            SkippedTerminalCount: skippedTerminal,
            RecoveredCount: recovered,
            RecoveryRequiredCount: recoveryRequired,
            CleanedOrphanTempCount: cleanedOrphans,
            Entries: entries.AsReadOnly());
    }

    public static WriteJournalRecoveryEntry RollbackJournalRecord(
        WriteJournalRecord record,
        string journalDirectory,
        DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
        WriteJournalState initialState = record.State;
        string fullJournalDir = Path.GetFullPath(journalDirectory);

        bool[] tempExistedBeforeCleanup = new bool[record.Files.Count];
        for (int i = 0; i < record.Files.Count; i++)
        {
            tempExistedBeforeCleanup[i] = !string.IsNullOrWhiteSpace(record.Files[i].StagedTempPath)
                && File.Exists(record.Files[i].StagedTempPath);
        }

        WriteJournalRecord rollingBack = record.State == WriteJournalState.RollingBack
            ? record
            : Transition(
                record,
                WriteJournalState.RollingBack,
                note: $"Rolling back pending transaction from state '{initialState}'.",
                utcNow: now);

        int cleanedTemps = 0;
        foreach (var file in rollingBack.Files)
        {
            if (!string.IsNullOrWhiteSpace(file.StagedTempPath) && TryDeleteQuietly(file.StagedTempPath))
            {
                cleanedTemps++;
            }
        }

        var manualInstructions = new List<string>();
        int restoredCount = 0;
        int deletedNewCount = 0;

        for (int i = rollingBack.Files.Count - 1; i >= 0; i--)
        {
            var file = rollingBack.Files[i];
            try
            {
                if (file.ExistedBefore)
                {
                    if (string.IsNullOrWhiteSpace(file.SourcePreSha256))
                    {
                        manualInstructions.Add($"[{rollingBack.TransactionId}] Missing SourcePreSha256 for '{file.TargetPath}'.");
                        continue;
                    }

                    if (File.Exists(file.TargetPath))
                    {
                        var (liveSha, liveLen) = ComputeFileSha256AndLength(file.TargetPath);
                        if (string.Equals(liveSha, file.SourcePreSha256, StringComparison.Ordinal)
                            && liveLen == file.SourcePreLength)
                        {
                            continue;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(file.BackupPath) || !File.Exists(file.BackupPath))
                    {
                        manualInstructions.Add(
                            $"[{rollingBack.TransactionId}] Backup missing for '{file.TargetPath}' (expected backup '{file.BackupPath ?? "<none>"}', original SHA-256 {file.SourcePreSha256}).");
                        continue;
                    }

                    var (bakSha, bakLen) = ComputeFileSha256AndLength(file.BackupPath);
                    if (!string.Equals(bakSha, file.SourcePreSha256, StringComparison.Ordinal)
                        || bakLen != file.SourcePreLength)
                    {
                        manualInstructions.Add(
                            $"[{rollingBack.TransactionId}] Backup '{file.BackupPath}' is corrupted (expected {file.SourcePreSha256}, found {bakSha}).");
                        continue;
                    }

                    string? parent = Path.GetDirectoryName(file.TargetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    string restoreTemp = $"{file.TargetPath}{RestoreTempMarker}{rollingBack.TransactionId}.{Guid.NewGuid().ToString("N")[..8]}";
                    try
                    {
                        CopyFileFlushed(file.BackupPath, restoreTemp);
                        File.Move(restoreTemp, file.TargetPath, overwrite: true);
                    }
                    finally
                    {
                        TryDeleteQuietly(restoreTemp);
                    }

                    var (restoredSha, restoredLen) = ComputeFileSha256AndLength(file.TargetPath);
                    if (!string.Equals(restoredSha, file.SourcePreSha256, StringComparison.Ordinal)
                        || restoredLen != file.SourcePreLength)
                    {
                        manualInstructions.Add($"[{rollingBack.TransactionId}] Post-restore SHA-256 verification failed for '{file.TargetPath}'.");
                        continue;
                    }

                    restoredCount++;
                }
                else
                {
                    if (File.Exists(file.TargetPath))
                    {
                        var (liveSha, liveLen) = ComputeFileSha256AndLength(file.TargetPath);
                        bool matchesExpected = !string.IsNullOrWhiteSpace(file.ExpectedNewSha256)
                            && string.Equals(liveSha, file.ExpectedNewSha256, StringComparison.Ordinal)
                            && liveLen == file.ExpectedNewLength;

                        if (matchesExpected)
                        {
                            File.Delete(file.TargetPath);
                            deletedNewCount++;
                        }
                        else if (file.Applied
                            || (initialState is WriteJournalState.Applying or WriteJournalState.Verifying or WriteJournalState.RollingBack or WriteJournalState.RecoveryRequired
                                && !tempExistedBeforeCleanup[i]))
                        {
                            manualInstructions.Add(
                                $"[{rollingBack.TransactionId}] Newly created target '{file.TargetPath}' has unexpected content (SHA-256 {liveSha}); refused automatic deletion.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                manualInstructions.Add($"[{rollingBack.TransactionId}] Failed restoring '{file.TargetPath}': {ex.Message}");
            }
        }

        if (manualInstructions.Count == 0)
        {
            CleanupEmptyCreatedDirectories(rollingBack.CreatedDirectories, rollingBack.RootDirectory);
            Transition(
                rollingBack,
                WriteJournalState.RolledBack,
                manualRecoveryInstructions: Array.Empty<string>(),
                note: $"Recovered from state '{initialState}'.",
                utcNow: now);

            return new WriteJournalRecoveryEntry(
                TransactionId: rollingBack.TransactionId,
                JournalFilePath: rollingBack.JournalFilePath,
                InitialState: initialState,
                FinalState: WriteJournalState.RolledBack,
                RestoredFileCount: restoredCount,
                DeletedNewFileCount: deletedNewCount,
                CleanedTempFileCount: cleanedTemps,
                RequiresManualRecovery: false,
                Summary: $"Rolled back pending transaction '{rollingBack.TransactionId}' from state '{initialState}'.",
                ManualRecoveryInstructions: Array.Empty<string>());
        }

        Transition(
            rollingBack,
            WriteJournalState.RecoveryRequired,
            manualRecoveryInstructions: manualInstructions.AsReadOnly(),
            note: $"Manual recovery required ({manualInstructions.Count} issue(s)).",
            utcNow: now);

        return new WriteJournalRecoveryEntry(
            TransactionId: rollingBack.TransactionId,
            JournalFilePath: rollingBack.JournalFilePath,
            InitialState: initialState,
            FinalState: WriteJournalState.RecoveryRequired,
            RestoredFileCount: restoredCount,
            DeletedNewFileCount: deletedNewCount,
            CleanedTempFileCount: cleanedTemps,
            RequiresManualRecovery: true,
            Summary: $"Transaction '{rollingBack.TransactionId}' requires manual recovery ({manualInstructions.Count} issue(s)).",
            ManualRecoveryInstructions: manualInstructions.AsReadOnly());
    }

    public static async Task<IndependentReopenValidationResult> VerifyWrittenTargetsIndependentlyAsync(
        IReadOnlyList<IndependentReopenTarget> targets,
        bool strictContainerTypeCheck = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var failures = new List<IndependentReopenFailure>();
        int verifiedUnity = 0;
        int verifiedResources = 0;
        int verifiedCatalogs = 0;
        int verifiedGeneric = 0;

        var targetLookupByDir = new Dictionary<string, List<IndependentReopenTarget>>(SafePathValidator.PathComparer);
        foreach (var target in targets)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(target.TargetPath)) ?? string.Empty;
            if (!targetLookupByDir.TryGetValue(dir, out var list))
            {
                list = new List<IndependentReopenTarget>();
                targetLookupByDir[dir] = list;
            }
            list.Add(target);
        }

        for (int i = 0; i < targets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = targets[i];
            string fullPath = Path.GetFullPath(target.TargetPath);

            if (!File.Exists(fullPath))
            {
                failures.Add(new IndependentReopenFailure(fullPath, "Written target file does not exist on disk.", Array.Empty<string>()));
                continue;
            }

            // 1. Always verify exact written SHA-256 and byte length if expected values were provided.
            if (!string.IsNullOrEmpty(target.ExpectedSha256))
            {
                var (diskSha, diskLen) = ComputeFileSha256AndLength(fullPath);
                if (!string.Equals(diskSha, target.ExpectedSha256, StringComparison.Ordinal)
                    || (target.ExpectedLength.HasValue && diskLen != target.ExpectedLength.Value))
                {
                    failures.Add(new IndependentReopenFailure(
                        fullPath,
                        $"On-disk SHA-256/length mismatch during independent verification (expected {target.ExpectedSha256}, found {diskSha}).",
                        Array.Empty<string>()));
                    continue;
                }
            }

            TargetContentKind kind = ClassifyWrittenTarget(fullPath, target, strictContainerTypeCheck);

            if (kind is TargetContentKind.UnityFsBundle or TargetContentKind.LegacyUnityBundle or TargetContentKind.SerializedFile)
            {
                var verifyRes = await VerifyUnityContainerOnDiskAsync(fullPath, kind == TargetContentKind.UnityFsBundle, cancellationToken).ConfigureAwait(false);
                if (!verifyRes.IsValid)
                {
                    failures.Add(new IndependentReopenFailure(
                        fullPath,
                        verifyRes.FailureReason ?? "Independent Unity container reopen verification failed.",
                        verifyRes.Diagnostics ?? Array.Empty<string>()));
                    continue;
                }
                verifiedUnity++;
            }
            else if (kind == TargetContentKind.ExternalResourceStream)
            {
                long resLen = new FileInfo(fullPath).Length;
                if (resLen <= 0)
                {
                    failures.Add(new IndependentReopenFailure(
                        fullPath,
                        $"External resource stream '{Path.GetFileName(fullPath)}' is empty (0 bytes).",
                        Array.Empty<string>()));
                    continue;
                }

                // If a companion SerializedFile exists in the same directory, verify streamed bounds against this resource.
                string dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
                string? companionErr = await VerifyCompanionResourceBoundsAgainstLiveContainersAsync(
                    fullPath,
                    resLen,
                    targetLookupByDir.TryGetValue(dir, out var siblings) ? siblings : Array.Empty<IndependentReopenTarget>(),
                    cancellationToken).ConfigureAwait(false);
                if (companionErr != null)
                {
                    failures.Add(new IndependentReopenFailure(fullPath, companionErr, new[] { companionErr }));
                    continue;
                }
                verifiedResources++;
            }
            else if (kind == TargetContentKind.AddressablesCatalog)
            {
                if (!AddressablesCatalogUpdater.TryVerifyCatalogAndHash(fullPath, out string? catErr))
                {
                    failures.Add(new IndependentReopenFailure(
                        fullPath,
                        catErr ?? $"Addressables catalog '{Path.GetFileName(fullPath)}' failed independent verification.",
                        catErr != null ? new[] { catErr } : Array.Empty<string>()));
                    continue;
                }
                verifiedCatalogs++;
            }
            else if (kind == TargetContentKind.AddressablesHash)
            {
                string? hashErr = VerifyPairedCatalogHashFile(fullPath);
                if (hashErr != null)
                {
                    failures.Add(new IndependentReopenFailure(fullPath, hashErr, new[] { hashErr }));
                    continue;
                }
                verifiedCatalogs++;
            }
            else
            {
                verifiedGeneric++;
            }
        }

        return new IndependentReopenValidationResult(
            Passed: failures.Count == 0,
            VerifiedUnityContainers: verifiedUnity,
            VerifiedResourceStreams: verifiedResources,
            VerifiedAddressablesCatalogs: verifiedCatalogs,
            VerifiedGenericFiles: verifiedGeneric,
            Failures: failures.AsReadOnly());
    }

    private static async Task<StagedFileVerificationResult> VerifyUnityContainerOnDiskAsync(
        string fullPath,
        bool isUnityFsBundle,
        CancellationToken cancellationToken)
    {
        if (isUnityFsBundle)
        {
            try
            {
                // Verify container block decompression and CRC32 integrity without full-bundle buffering.
                _ = UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(fullPath);
            }
            catch (Exception ex)
            {
                return StagedFileVerificationResult.Failed(
                    $"UnityFS container '{Path.GetFileName(fullPath)}' failed CRC/block integrity check: {ex.Message}",
                    new[] { ex.Message });
            }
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
            AssetOperationResult<int> loadResult = await manager.LoadFilesWithResultAsync(
                new[] { fullPath },
                cancellationToken).ConfigureAwait(false);

            var diagnostics = loadResult.Diagnostics
                .Select(static d => $"[{d.Severity}:{d.Code}] {d.Message}")
                .ToList();

            if (!loadResult.IsSuccess || loadResult.HasErrors)
            {
                string errSummary = loadResult.Diagnostics
                    .Where(static d => d.Severity == AssetDiagnosticSeverity.Error)
                    .Select(static d => d.Message)
                    .FirstOrDefault()
                    ?? $"Independent reopen load failed with status {loadResult.Status}.";
                return StagedFileVerificationResult.Failed(errSummary, diagnostics.AsReadOnly());
            }

            if (manager.assetsFileList.Count == 0)
            {
                return StagedFileVerificationResult.Failed(
                    $"Written Unity container '{Path.GetFileName(fullPath)}' produced zero SerializedFiles upon reopen.",
                    diagnostics.AsReadOnly());
            }

            string containerDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
            int totalObjects = 0;

            foreach (SerializedFile sf in manager.assetsFileList)
            {
                totalObjects += sf.Objects.Count;

                foreach (Object obj in sf.Objects)
                {
                    if (obj is Texture2D tex && tex.m_StreamData != null && tex.m_StreamData.size > 0 && !string.IsNullOrEmpty(tex.m_StreamData.path))
                    {
                        if (!ValidateDiskResourceRange(containerDir, tex.m_StreamData.path, tex.m_StreamData.offset, tex.m_StreamData.size, out string? err))
                        {
                            return StagedFileVerificationResult.Failed(err!, diagnostics.AsReadOnly());
                        }
                    }
                    else if (obj is Mesh mesh && mesh.m_StreamData != null && mesh.m_StreamData.size > 0 && !string.IsNullOrEmpty(mesh.m_StreamData.path))
                    {
                        if (!ValidateDiskResourceRange(containerDir, mesh.m_StreamData.path, mesh.m_StreamData.offset, mesh.m_StreamData.size, out string? err))
                        {
                            return StagedFileVerificationResult.Failed(err!, diagnostics.AsReadOnly());
                        }
                    }
                    else if (obj is AudioClip clip && !string.IsNullOrEmpty(clip.m_Source) && clip.m_Size > 0)
                    {
                        if (!ValidateDiskResourceRange(containerDir, clip.m_Source, clip.m_Offset, clip.m_Size, out string? err))
                        {
                            return StagedFileVerificationResult.Failed(err!, diagnostics.AsReadOnly());
                        }
                    }
                }
            }

            if (totalObjects <= 0)
            {
                return StagedFileVerificationResult.Failed(
                    $"Written Unity container '{Path.GetFileName(fullPath)}' contains zero objects upon reopen.",
                    diagnostics.AsReadOnly());
            }

            return StagedFileVerificationResult.Passed(manager.assetsFileList.Count, totalObjects, diagnostics.AsReadOnly());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return StagedFileVerificationResult.Failed(
                $"Independent Unity reopen failed for '{Path.GetFileName(fullPath)}': {ex.Message}",
                new[] { ex.Message });
        }
        finally
        {
            manager.Clear(resetSharedState: false);
        }
    }

    private static async Task<string?> VerifyCompanionResourceBoundsAgainstLiveContainersAsync(
        string resourcePath,
        long resourceLength,
        IReadOnlyList<IndependentReopenTarget> siblingTargets,
        CancellationToken cancellationToken)
    {
        string resFileName = Path.GetFileName(resourcePath);
        string dir = Path.GetDirectoryName(resourcePath) ?? string.Empty;

        var candidateContainers = new List<string>();
        foreach (var sibling in siblingTargets)
        {
            string siblingPath = Path.GetFullPath(sibling.TargetPath);
            if (string.Equals(siblingPath, resourcePath, SafePathValidator.PathComparison)) continue;
            if (!File.Exists(siblingPath)) continue;
            if (HasUnityContainerHeader(siblingPath))
            {
                candidateContainers.Add(siblingPath);
            }
        }

        // Also check conventional paired .assets file (e.g., sharedassets0.assets for sharedassets0.assets.resS).
        if (candidateContainers.Count == 0 && resFileName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
        {
            string paired = Path.Combine(dir, resFileName[..^".resS".Length]);
            if (File.Exists(paired) && HasUnityContainerHeader(paired))
            {
                candidateContainers.Add(paired);
            }
        }

        foreach (string containerPath in candidateContainers)
        {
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
                var load = await manager.LoadFilesWithResultAsync(new[] { containerPath }, cancellationToken).ConfigureAwait(false);
                if (!load.IsSuccess || load.HasErrors)
                {
                    return $"Companion Unity container '{Path.GetFileName(containerPath)}' failed reopen while validating '{resFileName}'.";
                }

                foreach (var sf in manager.assetsFileList)
                {
                    foreach (var obj in sf.Objects)
                    {
                        if (obj is Texture2D tex && tex.m_StreamData != null && tex.m_StreamData.size > 0
                            && MatchesResourceFileName(tex.m_StreamData.path, resFileName))
                        {
                            if (tex.m_StreamData.offset < 0 || tex.m_StreamData.offset > resourceLength - tex.m_StreamData.size)
                            {
                                return $"Texture2D '{tex.m_Name}' (PathID {tex.m_PathID}) stream range [{tex.m_StreamData.offset}..+{tex.m_StreamData.size}) exceeds '{resFileName}' length ({resourceLength} bytes).";
                            }
                        }
                        else if (obj is Mesh mesh && mesh.m_StreamData != null && mesh.m_StreamData.size > 0
                            && MatchesResourceFileName(mesh.m_StreamData.path, resFileName))
                        {
                            if (mesh.m_StreamData.offset < 0 || mesh.m_StreamData.offset > resourceLength - mesh.m_StreamData.size)
                            {
                                return $"Mesh '{mesh.m_Name}' (PathID {mesh.m_PathID}) stream range [{mesh.m_StreamData.offset}..+{mesh.m_StreamData.size}) exceeds '{resFileName}' length ({resourceLength} bytes).";
                            }
                        }
                        else if (obj is AudioClip clip && clip.m_Size > 0
                            && MatchesResourceFileName(clip.m_Source, resFileName))
                        {
                            if (clip.m_Offset < 0 || clip.m_Offset > resourceLength - clip.m_Size)
                            {
                                return $"AudioClip '{clip.m_Name}' (PathID {clip.m_PathID}) stream range [{clip.m_Offset}..+{clip.m_Size}) exceeds '{resFileName}' length ({resourceLength} bytes).";
                            }
                        }
                    }
                }
            }
            finally
            {
                manager.Clear(resetSharedState: false);
            }
        }

        return null;
    }

    private static bool ValidateDiskResourceRange(string containerDir, string resourcePath, long offset, long size, out string? error)
    {
        error = null;
        string normalized = resourcePath.Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string fileName = Path.GetFileName(normalized);
        if (string.IsNullOrEmpty(fileName))
        {
            return true;
        }

        string candidate = Path.Combine(containerDir, fileName);
        if (!File.Exists(candidate))
        {
            return true;
        }

        long fileLen = new FileInfo(candidate).Length;
        if (offset < 0 || size < 0 || offset > fileLen || size > fileLen - offset)
        {
            error = $"Streamed resource reference '{fileName}' (offset={offset}, size={size}) exceeds on-disk resource length ({fileLen} bytes).";
            return false;
        }

        return true;
    }

    private static string? VerifyPairedCatalogHashFile(string hashPath)
    {
        string? dir = Path.GetDirectoryName(hashPath);
        if (string.IsNullOrEmpty(dir))
        {
            return null;
        }

        string stem = Path.GetFileNameWithoutExtension(hashPath);
        string jsonCandidate = Path.Combine(dir, stem + ".json");
        string binCandidate = Path.Combine(dir, stem + ".bin");
        string? pairedCatalog = File.Exists(jsonCandidate) ? jsonCandidate : (File.Exists(binCandidate) ? binCandidate : null);
        if (pairedCatalog == null)
        {
            return null;
        }

        string expectedHash = AddressablesCatalogUpdater.ComputeCatalogHash(pairedCatalog);
        string actualHash = File.ReadAllText(hashPath, Encoding.UTF8).Trim();
        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            return $"Addressables sidecar hash '{Path.GetFileName(hashPath)}' does not match '{Path.GetFileName(pairedCatalog)}' (expected '{expectedHash}', found '{actualHash}').";
        }

        return null;
    }

    private enum TargetContentKind
    {
        GenericFile,
        UnityFsBundle,
        LegacyUnityBundle,
        SerializedFile,
        ExternalResourceStream,
        AddressablesCatalog,
        AddressablesHash
    }

    private static TargetContentKind ClassifyWrittenTarget(
        string fullPath,
        IndependentReopenTarget target,
        bool strictContainerTypeCheck)
    {
        string fileName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath);

        if (fileName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
        {
            return TargetContentKind.ExternalResourceStream;
        }

        if (ext.Equals(".hash", StringComparison.OrdinalIgnoreCase))
        {
            return TargetContentKind.AddressablesHash;
        }

        byte[] header = ReadHeaderBytes(fullPath, 512, out long fileLength);
        if (TryClassifyUnityBundleHeader(header, out var bundleKind))
        {
            return bundleKind;
        }
        if (header.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic)
        {
            return TargetContentKind.AddressablesCatalog;
        }
        if (header.Length >= 16 && UnityHeaderProbe.IsSerializedFileHeader(header, fileLength))
        {
            return TargetContentKind.SerializedFile;
        }
        if (target.IsCatalogUpdate || LooksLikeAddressablesCatalogJson(fileName, header))
        {
            return TargetContentKind.AddressablesCatalog;
        }

        if (strictContainerTypeCheck || target.RequireContainerReopen)
        {
            // If a backup exists and the original file was a valid Unity container or Addressables catalog,
            // enforce that the written replacement is also a valid Unity container / catalog.
            if (!string.IsNullOrWhiteSpace(target.BackupPath) && File.Exists(target.BackupPath))
            {
                byte[] origHeader = ReadHeaderBytes(target.BackupPath, 512, out long origFileLength);
                if (TryClassifyUnityBundleHeader(origHeader, out var origBundleKind))
                {
                    return origBundleKind;
                }
                if (origHeader.Length >= 16 && UnityHeaderProbe.IsSerializedFileHeader(origHeader, origFileLength))
                {
                    return TargetContentKind.SerializedFile;
                }
                if (origHeader.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(origHeader.AsSpan(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic)
                {
                    return TargetContentKind.AddressablesCatalog;
                }
            }

            if (ext.Equals(".bundle", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".unity3d", StringComparison.OrdinalIgnoreCase))
            {
                return TargetContentKind.UnityFsBundle;
            }
            if (ext.Equals(".assets", StringComparison.OrdinalIgnoreCase))
            {
                return TargetContentKind.SerializedFile;
            }
            if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                && fileName.Contains("catalog", StringComparison.OrdinalIgnoreCase))
            {
                return TargetContentKind.AddressablesCatalog;
            }
            if (ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)
                && fileName.Contains("catalog", StringComparison.OrdinalIgnoreCase))
            {
                return TargetContentKind.AddressablesCatalog;
            }
        }

        return TargetContentKind.GenericFile;
    }

    private static bool TryClassifyUnityBundleHeader(ReadOnlySpan<byte> header, out TargetContentKind kind)
    {
        if (UnityHeaderProbe.TryProbeUnityBundleSignature(header, out var signatureKind, out _, out _))
        {
            if (signatureKind == UnityBundleSignatureKind.UnityFS)
            {
                kind = TargetContentKind.UnityFsBundle;
                return true;
            }
            if (signatureKind is UnityBundleSignatureKind.UnityWeb or UnityBundleSignatureKind.UnityRaw)
            {
                kind = TargetContentKind.LegacyUnityBundle;
                return true;
            }
        }

        kind = TargetContentKind.GenericFile;
        return false;
    }

    private static bool LooksLikeAddressablesCatalogJson(string fileName, byte[] header)
    {
        if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || header.Length == 0)
        {
            return false;
        }

        string sample = Encoding.UTF8.GetString(header);
        return sample.Contains("m_EntryDataString", StringComparison.Ordinal)
            || sample.Contains("m_InternalIds", StringComparison.Ordinal)
            || sample.Contains("m_LocatorId", StringComparison.Ordinal);
    }

    private static bool HasUnityContainerHeader(string path)
    {
        byte[] header = ReadHeaderBytes(path, 512, out long fileLength);
        return TryClassifyUnityBundleHeader(header, out _)
            || (header.Length >= 16 && UnityHeaderProbe.IsSerializedFileHeader(header, fileLength));
    }

    private static bool MatchesResourceFileName(string? streamPath, string expectedFileName)
    {
        if (string.IsNullOrWhiteSpace(streamPath))
        {
            return false;
        }
        string normalized = streamPath.Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return string.Equals(Path.GetFileName(normalized), expectedFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] ReadHeaderBytes(string path, int maxBytes, out long fileLength)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        fileLength = fs.Length;
        int toRead = (int)Math.Min(maxBytes, fileLength);
        if (toRead <= 0)
        {
            return Array.Empty<byte>();
        }
        byte[] buf = new byte[toRead];
        int total = 0;
        while (total < toRead)
        {
            int r = fs.Read(buf, total, toRead - total);
            if (r <= 0) break;
            total += r;
        }
        return total == toRead ? buf : buf.AsSpan(0, total).ToArray();
    }

    private static bool IsValidTransition(WriteJournalState from, WriteJournalState to)
    {
        if (from == to)
        {
            return true;
        }

        return from switch
        {
            WriteJournalState.Preparing => to is WriteJournalState.Staged or WriteJournalState.RollingBack or WriteJournalState.RolledBack or WriteJournalState.RecoveryRequired,
            WriteJournalState.Staged => to is WriteJournalState.Applying or WriteJournalState.RollingBack or WriteJournalState.RolledBack or WriteJournalState.RecoveryRequired,
            WriteJournalState.Applying => to is WriteJournalState.Verifying or WriteJournalState.RollingBack or WriteJournalState.RolledBack or WriteJournalState.RecoveryRequired,
            WriteJournalState.Verifying => to is WriteJournalState.Committed or WriteJournalState.RollingBack or WriteJournalState.RolledBack or WriteJournalState.RecoveryRequired,
            WriteJournalState.RollingBack => to is WriteJournalState.RolledBack or WriteJournalState.RecoveryRequired,
            WriteJournalState.RecoveryRequired => to is WriteJournalState.RollingBack or WriteJournalState.RolledBack or WriteJournalState.RecoveryRequired,
            _ => false
        };
    }

    private static WriteJournalState MapFromTransactionState(TransactionJournalState state) => state switch
    {
        TransactionJournalState.Preparing => WriteJournalState.Preparing,
        TransactionJournalState.Staged => WriteJournalState.Staged,
        TransactionJournalState.BackupsCreated => WriteJournalState.Staged,
        TransactionJournalState.Applying => WriteJournalState.Applying,
        TransactionJournalState.Verifying => WriteJournalState.Verifying,
        TransactionJournalState.Committed => WriteJournalState.Committed,
        TransactionJournalState.RollingBack => WriteJournalState.RollingBack,
        TransactionJournalState.RolledBack => WriteJournalState.RolledBack,
        TransactionJournalState.RecoveryRequired => WriteJournalState.RecoveryRequired,
        _ => WriteJournalState.RecoveryRequired
    };

    private static void ValidateTransactionId(string txId)
    {
        if (string.IsNullOrWhiteSpace(txId)
            || !SafePathValidator.TryNormalizeRelativePath(txId, out string normalized, out _)
            || normalized.Contains('/')
            || !string.Equals(normalized, txId, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Invalid or unsafe TransactionId '{txId}'.");
        }
    }

    private static void PersistAtomic(WriteJournalRecord record, string fullJournalDir)
    {
        Directory.CreateDirectory(fullJournalDir);
        string journalPath = Path.GetFullPath(record.JournalFilePath);
        string tempPath = $"{journalPath}{JournalTempToken}{Guid.NewGuid().ToString("N")[..12]}";
        byte[] bytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(record, JsonOptions));

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, FileOptions.SequentialScan))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, journalPath, overwrite: true);
        }
        finally
        {
            TryDeleteQuietly(tempPath);
        }
    }

    internal static (string Sha256, long Length) ComputeFileSha256AndLength(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        long total = 0;
        try
        {
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                total += read;
            }
            return (Convert.ToHexStringLower(hasher.GetHashAndReset()), total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CopyFileFlushed(string sourcePath, string destinationPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamingBufferSize, FileOptions.SequentialScan);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        try
        {
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                dst.Write(buffer, 0, read);
            }
            dst.Flush(flushToDisk: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CleanupEmptyCreatedDirectories(IReadOnlyList<string> createdDirectories, string? rootDirectory)
    {
        if (createdDirectories.Count == 0)
        {
            return;
        }

        string? fullRoot = string.IsNullOrWhiteSpace(rootDirectory) ? null : Path.GetFullPath(rootDirectory);
        foreach (string dir in createdDirectories.OrderByDescending(static d => d.Length))
        {
            try
            {
                if (fullRoot != null && !SafePathValidator.IsPathWithinRoot(fullRoot, dir, allowEqualToRoot: false))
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
            }
        }
    }

    private static bool TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }
}

public sealed record IndependentReopenTarget(
    string TargetPath,
    string? ExpectedSha256 = null,
    long? ExpectedLength = null,
    string? BackupPath = null,
    bool IsCatalogUpdate = false,
    bool RequireContainerReopen = false);
