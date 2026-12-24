using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace AssetStudio.Storage;

public sealed record StorageCleanupPolicy
{
    public static StorageCleanupPolicy Default { get; } = new();

    public TimeSpan StaleTempMinAge { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan ExpiredCheckpointMaxAge { get; init; } = TimeSpan.FromDays(7);
    public bool CleanOrphanTempFiles { get; init; } = true;
    public bool CleanAbandonedWorkspaces { get; init; } = true;
    public bool CleanExpiredCheckpoints { get; init; } = true;
    public bool CleanCorruptSidecars { get; init; } = true;
    public bool CleanIncompatibleSchemaMarkers { get; init; } = false;
    public int? ExpectedSchemaVersion { get; init; }
    public bool DryRun { get; init; } = false;
    public DateTimeOffset? NowUtc { get; init; }
}

public sealed record StorageCleanupReport(
    string RootDirectory,
    int DeletedFiles,
    int DeletedDirectories,
    long ReclaimedBytes,
    int InvalidEntriesRemoved,
    int SkippedActive,
    int SkippedProtected,
    int RejectedUnsafe,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Errors);

public static class SafeStorageCleaner
{
    private const int GraphSidecarHeaderByteLength = 120;
    private const int IndexSidecarHeaderByteLength = 112;
    private const ulong IndexSidecarMagicValue = 0x3130305844495341UL;
    private const string ActiveLockPrefix = ".active.";
    private const string ActiveLockSuffix = ".lock";

    private static readonly string[] s_allowedLegacyCacheSubdirectories =
    [
        "IndexCache",
        "PreviewCache",
        "DecompressedCache",
        "ThumbnailCache",
        "ShaderCache",
        "Temp"
    ];

    private static readonly string[] s_orphanPrefixes =
    [
        "temp_video_",
        "assetstudio_audio_",
        "AssetStudioSplitEdit-",
        "as-tx-verify-",
        "AssetStudio_CliUnityPkg_"
    ];

    private static readonly string[] s_abandonedStagingPrefixes =
    [
        "AssetStudioSplitEdit-",
        "as-tx-verify-",
        "AssetStudio_CliUnityPkg_"
    ];

    private static readonly Regex s_embeddedPidRegex = new(
        @"(?:[.\-]pid(?<pid>\d+)\.|[.\-](?<pid>\d+)[.\-][0-9a-fA-F]{32}(?:\.|$))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static StorageCleanupReport CleanOwnedDirectory(
        string rootDirectory,
        StorageCleanupPolicy? policy = null,
        IEnumerable<string>? additionalProtectedRoots = null,
        Func<string, bool>? isPathActive = null,
        Action<long, long>? onReclaimedAndInvalid = null,
        CancellationToken ct = default)
    {
        policy ??= StorageCleanupPolicy.Default;
        var diagnostics = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            diagnostics.Add("Root directory was null or empty.");
            return new StorageCleanupReport(rootDirectory ?? string.Empty, 0, 0, 0, 0, 0, 0, 1, diagnostics, errors);
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = StoragePathProtection.NormalizeFullPath(rootDirectory);
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Invalid root directory '{rootDirectory}': {ex.Message}");
            return new StorageCleanupReport(rootDirectory, 0, 0, 0, 0, 0, 0, 1, diagnostics, errors);
        }

        if (StoragePathProtection.IsFileSystemRoot(normalizedRoot))
        {
            diagnostics.Add($"Refused cleanup on filesystem root '{normalizedRoot}'.");
            return new StorageCleanupReport(normalizedRoot, 0, 0, 0, 0, 0, 0, 1, diagnostics, errors);
        }

        if (!Directory.Exists(normalizedRoot))
        {
            return new StorageCleanupReport(normalizedRoot, 0, 0, 0, 0, 0, 0, 0, diagnostics, errors);
        }

        if (StoragePathProtection.HasReparsePointInChain(normalizedRoot, normalizedRoot))
        {
            diagnostics.Add($"Refused cleanup on reparse point root '{normalizedRoot}'.");
            return new StorageCleanupReport(normalizedRoot, 0, 0, 0, 0, 0, 0, 1, diagnostics, errors);
        }

        if (!StoragePathProtection.HasValidOwnershipMarker(normalizedRoot)
            && !IsAllowedLegacyAssetStudioCacheDirectory(normalizedRoot))
        {
            diagnostics.Add($"Refused cleanup on unowned directory '{normalizedRoot}' (missing valid ownership marker).");
            return new StorageCleanupReport(normalizedRoot, 0, 0, 0, 0, 0, 0, 1, diagnostics, errors);
        }

        if (StoragePathProtection.IsProtectedPath(normalizedRoot, additionalProtectedRoots))
        {
            diagnostics.Add($"Refused cleanup on protected directory '{normalizedRoot}'.");
            return new StorageCleanupReport(normalizedRoot, 0, 0, 0, 0, 0, 0, 1, diagnostics, errors);
        }

        var state = new CleanupCounters();
        DateTimeOffset nowUtc = policy.NowUtc ?? DateTimeOffset.UtcNow;
        var stack = new Stack<string>();
        stack.Push(normalizedRoot);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string currentDir = stack.Pop();

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"Failed enumerating directories in '{currentDir}': {ex.Message}");
                continue;
            }

            for (int i = 0; i < subDirs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string subDir = subDirs[i];

                if (StoragePathProtection.HasReparsePointInChain(normalizedRoot, subDir)
                    || !StoragePathProtection.IsStrictlyInsideRoot(normalizedRoot, subDir))
                {
                    state.RejectedUnsafe++;
                    diagnostics.Add($"Skipped unsafe subdirectory '{subDir}'.");
                    continue;
                }

                if (StoragePathProtection.IsProtectedPath(subDir, additionalProtectedRoots))
                {
                    state.SkippedProtected++;
                    continue;
                }

                if (isPathActive != null && isPathActive(subDir))
                {
                    state.SkippedActive++;
                    continue;
                }

                if (policy.CleanAbandonedWorkspaces
                    && TryHandleWorkspaceOrStagingDirectory(
                        normalizedRoot,
                        subDir,
                        policy,
                        nowUtc,
                        additionalProtectedRoots,
                        isPathActive,
                        diagnostics,
                        errors,
                        state,
                        out bool handledDirectory))
                {
                    if (handledDirectory)
                    {
                        continue;
                    }
                }

                stack.Push(subDir);
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"Failed enumerating files in '{currentDir}': {ex.Message}");
                continue;
            }

            for (int i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                ProcessFile(
                    normalizedRoot,
                    files[i],
                    policy,
                    nowUtc,
                    additionalProtectedRoots,
                    isPathActive,
                    diagnostics,
                    errors,
                    state);
            }
        }

        if (!policy.DryRun && (state.ReclaimedBytes > 0 || state.InvalidEntriesRemoved > 0))
        {
            onReclaimedAndInvalid?.Invoke(state.ReclaimedBytes, state.InvalidEntriesRemoved);
        }

        return new StorageCleanupReport(
            RootDirectory: normalizedRoot,
            DeletedFiles: state.DeletedFiles,
            DeletedDirectories: state.DeletedDirectories,
            ReclaimedBytes: state.ReclaimedBytes,
            InvalidEntriesRemoved: state.InvalidEntriesRemoved,
            SkippedActive: state.SkippedActive,
            SkippedProtected: state.SkippedProtected,
            RejectedUnsafe: state.RejectedUnsafe,
            Diagnostics: diagnostics,
            Errors: errors);
    }

    public static bool TryCheckPidAlive(int pid, DateTimeOffset? referenceUtc = null)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            if (referenceUtc is DateTimeOffset refTime)
            {
                try
                {
                    DateTimeOffset startUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
                    // If the running process started well after the marker was created, the PID was recycled.
                    if (startUtc > refTime.AddSeconds(2))
                    {
                        return false;
                    }
                }
                catch (Win32Exception)
                {
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }

            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
    }

    private static bool IsAllowedLegacyAssetStudioCacheDirectory(string normalizedRoot)
    {
        string? appDataRoot = StoragePathProtection.TryGetDefaultAppDataAssetStudioRoot();
        if (appDataRoot == null)
        {
            return false;
        }

        for (int i = 0; i < s_allowedLegacyCacheSubdirectories.Length; i++)
        {
            string allowed = Path.Combine(appDataRoot, s_allowedLegacyCacheSubdirectories[i]);
            if (string.Equals(normalizedRoot, allowed, StoragePathProtection.PathComparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryHandleWorkspaceOrStagingDirectory(
        string normalizedRoot,
        string subDir,
        StorageCleanupPolicy policy,
        DateTimeOffset nowUtc,
        IEnumerable<string>? additionalProtectedRoots,
        Func<string, bool>? isPathActive,
        List<string> diagnostics,
        List<string> errors,
        CleanupCounters state,
        out bool handledDirectory)
    {
        handledDirectory = false;
        string[] lockFiles;
        try
        {
            lockFiles = Directory.GetFiles(subDir, $"{ActiveLockPrefix}*{ActiveLockSuffix}", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Failed inspecting lock markers in '{subDir}': {ex.Message}");
            handledDirectory = true;
            return true;
        }

        if (lockFiles.Length > 0)
        {
            handledDirectory = true;
            bool anyActive = false;
            DateTimeOffset latestWriteUtc = DateTimeOffset.MinValue;

            for (int i = 0; i < lockFiles.Length; i++)
            {
                string lockFile = lockFiles[i];
                DateTimeOffset lockWriteUtc = GetLastWriteTimeUtcSafe(lockFile);
                if (lockWriteUtc > latestWriteUtc)
                {
                    latestWriteUtc = lockWriteUtc;
                }

                if (IsFileLocked(lockFile))
                {
                    anyActive = true;
                    break;
                }

                if (TryParseActiveLockPid(Path.GetFileName(lockFile), out int lockPid)
                    && TryCheckPidAlive(lockPid, lockWriteUtc))
                {
                    anyActive = true;
                    break;
                }
            }

            if (anyActive || (nowUtc - latestWriteUtc) < policy.StaleTempMinAge)
            {
                state.SkippedActive++;
                return true;
            }

            DeleteDirectorySafely(normalizedRoot, subDir, policy.DryRun, additionalProtectedRoots, isPathActive, diagnostics, errors, state);
            return true;
        }

        string dirName = Path.GetFileName(subDir);
        if (HasPrefix(dirName, s_abandonedStagingPrefixes))
        {
            DateTimeOffset dirAgeRef = GetLastWriteTimeUtcSafe(subDir);
            if ((nowUtc - dirAgeRef) < policy.StaleTempMinAge)
            {
                handledDirectory = true;
                state.SkippedActive++;
                return true;
            }

            if (TryExtractEmbeddedPid(dirName, out int stagingPid) && TryCheckPidAlive(stagingPid, dirAgeRef))
            {
                handledDirectory = true;
                state.SkippedActive++;
                return true;
            }

            handledDirectory = true;
            DeleteDirectorySafely(normalizedRoot, subDir, policy.DryRun, additionalProtectedRoots, isPathActive, diagnostics, errors, state);
            return true;
        }

        return false;
    }

    private static void ProcessFile(
        string normalizedRoot,
        string filePath,
        StorageCleanupPolicy policy,
        DateTimeOffset nowUtc,
        IEnumerable<string>? additionalProtectedRoots,
        Func<string, bool>? isPathActive,
        List<string> diagnostics,
        List<string> errors,
        CleanupCounters state)
    {
        string fileName = Path.GetFileName(filePath);
        if (string.Equals(fileName, StoragePathProtection.OwnerMarkerFileName, StringComparison.OrdinalIgnoreCase)
            || (fileName.StartsWith(ActiveLockPrefix, StringComparison.OrdinalIgnoreCase)
                && fileName.EndsWith(ActiveLockSuffix, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (StoragePathProtection.HasReparsePointInChain(normalizedRoot, filePath)
            || !StoragePathProtection.IsStrictlyInsideRoot(normalizedRoot, filePath))
        {
            state.RejectedUnsafe++;
            diagnostics.Add($"Skipped unsafe file '{filePath}'.");
            return;
        }

        if (StoragePathProtection.IsProtectedPath(filePath, additionalProtectedRoots))
        {
            state.SkippedProtected++;
            return;
        }

        if (isPathActive != null && isPathActive(filePath))
        {
            state.SkippedActive++;
            return;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(filePath);
            if (!info.Exists)
            {
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Failed reading metadata for '{filePath}': {ex.Message}");
            return;
        }

        DateTimeOffset lastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        TimeSpan age = nowUtc - lastWriteUtc;

        if (!TryClassifyEligibleFile(filePath, fileName, info.Length, age, lastWriteUtc, policy, out bool isInvalidEntry, out bool isActiveSkip))
        {
            if (isActiveSkip)
            {
                state.SkippedActive++;
            }

            return;
        }

        if (IsFileLocked(filePath))
        {
            state.SkippedActive++;
            return;
        }

        long length = info.Length;
        if (policy.DryRun)
        {
            state.DeletedFiles++;
            state.ReclaimedBytes += length;
            if (isInvalidEntry)
            {
                state.InvalidEntriesRemoved++;
            }

            return;
        }

        try
        {
            File.Delete(filePath);
            state.DeletedFiles++;
            state.ReclaimedBytes += length;
            if (isInvalidEntry)
            {
                state.InvalidEntriesRemoved++;
            }
        }
        catch (IOException ex)
        {
            state.SkippedActive++;
            errors.Add($"Skipped locked/in-use file '{filePath}': {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            errors.Add($"Access denied deleting '{filePath}': {ex.Message}");
        }
    }

    private static bool TryClassifyEligibleFile(
        string filePath,
        string fileName,
        long fileLength,
        TimeSpan age,
        DateTimeOffset lastWriteUtc,
        StorageCleanupPolicy policy,
        out bool isInvalidEntry,
        out bool isActiveSkip)
    {
        isInvalidEntry = false;
        isActiveSkip = false;

        if (policy.CleanOrphanTempFiles && IsOrphanTempFileName(fileName))
        {
            if (age < policy.StaleTempMinAge)
            {
                isActiveSkip = true;
                return false;
            }

            if (TryExtractEmbeddedPid(fileName, out int pid) && TryCheckPidAlive(pid, lastWriteUtc))
            {
                isActiveSkip = true;
                return false;
            }

            return true;
        }

        if (policy.CleanExpiredCheckpoints
            && fileName.EndsWith(".checkpoint.json", StringComparison.OrdinalIgnoreCase))
        {
            if (age >= policy.ExpiredCheckpointMaxAge)
            {
                return true;
            }

            return false;
        }

        if (policy.CleanCorruptSidecars && IsSidecarFileName(fileName))
        {
            if (age < policy.StaleTempMinAge)
            {
                return false;
            }

            if (IsSidecarCorrupt(filePath, fileName, fileLength))
            {
                isInvalidEntry = true;
                return true;
            }

            return false;
        }

        if (policy.CleanIncompatibleSchemaMarkers
            && policy.ExpectedSchemaVersion is int expectedSchema
            && IsSchemaMarkerFileName(fileName))
        {
            if (age < policy.StaleTempMinAge)
            {
                return false;
            }

            if (IsSchemaIncompatible(filePath, expectedSchema))
            {
                isInvalidEntry = true;
                return true;
            }
        }

        return false;
    }

    private static void DeleteDirectorySafely(
        string normalizedRoot,
        string targetDir,
        bool dryRun,
        IEnumerable<string>? additionalProtectedRoots,
        Func<string, bool>? isPathActive,
        List<string> diagnostics,
        List<string> errors,
        CleanupCounters state)
    {
        if (StoragePathProtection.ContainsProtectedDescendant(targetDir, additionalProtectedRoots))
        {
            state.SkippedProtected++;
            diagnostics.Add($"Preserved directory '{targetDir}' because it contains a protected or reparse entry.");
            return;
        }

        var contentFilesToDelete = new List<(string Path, long Length)>();
        var lockFilesToDeleteLast = new List<(string Path, long Length)>();
        var dirsToDelete = new List<string>();
        var walkStack = new Stack<string>();
        walkStack.Push(targetDir);

        while (walkStack.Count > 0)
        {
            string current = walkStack.Pop();
            if (StoragePathProtection.HasReparsePointInChain(normalizedRoot, current)
                || !StoragePathProtection.IsStrictlyInsideRoot(normalizedRoot, current))
            {
                state.RejectedUnsafe++;
                diagnostics.Add($"Aborted deletion of directory '{targetDir}' due to unsafe child '{current}'.");
                return;
            }

            if (StoragePathProtection.IsProtectedPath(current, additionalProtectedRoots))
            {
                state.SkippedProtected++;
                diagnostics.Add($"Aborted deletion of directory '{targetDir}' due to protected child '{current}'.");
                return;
            }

            if (isPathActive != null && isPathActive(current))
            {
                state.SkippedActive++;
                diagnostics.Add($"Aborted deletion of directory '{targetDir}' due to active child directory '{current}'.");
                return;
            }

            dirsToDelete.Add(current);

            try
            {
                foreach (string childDir in Directory.GetDirectories(current))
                {
                    walkStack.Push(childDir);
                }

                foreach (string childFile in Directory.GetFiles(current))
                {
                    if (StoragePathProtection.HasReparsePointInChain(normalizedRoot, childFile)
                        || !StoragePathProtection.IsStrictlyInsideRoot(normalizedRoot, childFile))
                    {
                        state.RejectedUnsafe++;
                        diagnostics.Add($"Aborted deletion of directory '{targetDir}' due to unsafe file '{childFile}'.");
                        return;
                    }

                    if (StoragePathProtection.IsProtectedPath(childFile, additionalProtectedRoots))
                    {
                        state.SkippedProtected++;
                        diagnostics.Add($"Aborted deletion of directory '{targetDir}' due to protected file '{childFile}'.");
                        return;
                    }

                    if ((isPathActive != null && isPathActive(childFile)) || IsFileLocked(childFile))
                    {
                        state.SkippedActive++;
                        diagnostics.Add($"Aborted deletion of directory '{targetDir}' due to active or locked file '{childFile}'.");
                        return;
                    }

                    long len = new FileInfo(childFile).Length;
                    string childName = Path.GetFileName(childFile);
                    if (IsActiveLockFileName(childName))
                    {
                        lockFilesToDeleteLast.Add((childFile, len));
                    }
                    else
                    {
                        contentFilesToDelete.Add((childFile, len));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"Failed scanning abandoned directory '{current}': {ex.Message}");
                return;
            }
        }

        if (dryRun)
        {
            state.DeletedFiles += contentFilesToDelete.Count + lockFilesToDeleteLast.Count;
            for (int i = 0; i < contentFilesToDelete.Count; i++)
            {
                state.ReclaimedBytes += contentFilesToDelete[i].Length;
            }

            for (int i = 0; i < lockFilesToDeleteLast.Count; i++)
            {
                state.ReclaimedBytes += lockFilesToDeleteLast[i].Length;
            }

            state.DeletedDirectories += dirsToDelete.Count;
            return;
        }

        bool allFilesDeleted = DeleteFileBatch(contentFilesToDelete, errors, state);
        if (!allFilesDeleted)
        {
            return;
        }

        if (!DeleteFileBatch(lockFilesToDeleteLast, errors, state))
        {
            return;
        }

        for (int i = dirsToDelete.Count - 1; i >= 0; i--)
        {
            string dir = dirsToDelete[i];
            try
            {
                Directory.Delete(dir, recursive: false);
                state.DeletedDirectories++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"Failed deleting abandoned directory '{dir}': {ex.Message}");
            }
        }
    }

    private static bool DeleteFileBatch(
        List<(string Path, long Length)> files,
        List<string> errors,
        CleanupCounters state)
    {
        bool allDeleted = true;
        for (int i = 0; i < files.Count; i++)
        {
            (string path, long len) = files[i];
            try
            {
                File.Delete(path);
                state.DeletedFiles++;
                state.ReclaimedBytes += len;
            }
            catch (IOException ex)
            {
                allDeleted = false;
                state.SkippedActive++;
                errors.Add($"Skipped locked file '{path}' inside abandoned directory: {ex.Message}");
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                allDeleted = false;
                errors.Add($"Access denied deleting '{path}' inside abandoned directory: {ex.Message}");
                break;
            }
        }

        return allDeleted;
    }

    private static bool IsActiveLockFileName(string fileName)
        => fileName.StartsWith(ActiveLockPrefix, StringComparison.OrdinalIgnoreCase)
           && fileName.EndsWith(ActiveLockSuffix, StringComparison.OrdinalIgnoreCase);

    private static bool IsOrphanTempFileName(string fileName)
        => fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
           || fileName.Contains(".tmp.", StringComparison.OrdinalIgnoreCase)
           || fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
           || HasPrefix(fileName, s_orphanPrefixes);

    private static bool IsSidecarFileName(string fileName)
        => fileName.EndsWith(".graph.ascg", StringComparison.OrdinalIgnoreCase)
           || fileName.EndsWith(".idx", StringComparison.OrdinalIgnoreCase)
           || fileName.EndsWith(".unreadable.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsSchemaMarkerFileName(string fileName)
        => string.Equals(fileName, "schema-version.json", StringComparison.OrdinalIgnoreCase)
           || fileName.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsSidecarCorrupt(string filePath, string fileName, long fileLength)
    {
        try
        {
            if (fileName.EndsWith(".graph.ascg", StringComparison.OrdinalIgnoreCase))
            {
                if (fileLength < GraphSidecarHeaderByteLength)
                {
                    return true;
                }

                Span<byte> header = stackalloc byte[4];
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                int read = ReadHeader(stream, header);
                return read < 4 || !header.SequenceEqual("ASCG"u8);
            }

            if (fileName.EndsWith(".idx", StringComparison.OrdinalIgnoreCase))
            {
                if (fileLength < IndexSidecarHeaderByteLength)
                {
                    return true;
                }

                Span<byte> header = stackalloc byte[8];
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                int read = ReadHeader(stream, header);
                return read < 8 || BinaryPrimitives.ReadUInt64LittleEndian(header) != IndexSidecarMagicValue;
            }

            if (fileName.EndsWith(".unreadable.json", StringComparison.OrdinalIgnoreCase))
            {
                if (fileLength == 0)
                {
                    return true;
                }

                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using JsonDocument _ = JsonDocument.Parse(stream);
                return false;
            }

            return false;
        }
        catch (JsonException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSchemaIncompatible(string filePath, int expectedSchemaVersion)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using JsonDocument doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
                {
                    return !prop.Value.TryGetInt32(out int actualSchema) || actualSchema != expectedSchemaVersion;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int ReadHeader(Stream stream, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination.Slice(total));
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static bool IsFileLocked(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool TryParseActiveLockPid(string fileName, out int pid)
    {
        pid = 0;
        if (!fileName.StartsWith(ActiveLockPrefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(ActiveLockSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> inner = fileName.AsSpan(
            ActiveLockPrefix.Length,
            fileName.Length - ActiveLockPrefix.Length - ActiveLockSuffix.Length);
        return int.TryParse(inner, out pid) && pid > 0;
    }

    private static bool TryExtractEmbeddedPid(string name, out int pid)
    {
        pid = 0;
        Match match = s_embeddedPidRegex.Match(name);
        if (!match.Success)
        {
            return false;
        }

        Group group = match.Groups["pid"];
        return group.Success && int.TryParse(group.Value, out pid) && pid > 0;
    }

    private static bool HasPrefix(string value, string[] prefixes)
    {
        for (int i = 0; i < prefixes.Length; i++)
        {
            if (value.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTimeOffset GetLastWriteTimeUtcSafe(string path)
    {
        try
        {
            DateTime utc = File.Exists(path)
                ? File.GetLastWriteTimeUtc(path)
                : Directory.GetLastWriteTimeUtc(path);
            return new DateTimeOffset(utc, TimeSpan.Zero);
        }
        catch
        {
            return DateTimeOffset.UtcNow;
        }
    }

    private sealed class CleanupCounters
    {
        public int DeletedFiles;
        public int DeletedDirectories;
        public long ReclaimedBytes;
        public int InvalidEntriesRemoved;
        public int SkippedActive;
        public int SkippedProtected;
        public int RejectedUnsafe;
    }
}
