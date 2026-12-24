using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AssetStudio.Storage;

public sealed class TempWorkspaceLease : IDisposable
{
    private FileStream? _lockStream;

    public string DirectoryPath { get; }
    public string LockFilePath { get; }
    public string RootTempDirectory { get; }

    internal TempWorkspaceLease(string directoryPath, string lockFilePath, string rootTempDirectory, FileStream lockStream)
    {
        DirectoryPath = directoryPath;
        LockFilePath = lockFilePath;
        RootTempDirectory = rootTempDirectory;
        _lockStream = lockStream;
    }

    public void Dispose()
    {
        FileStream? stream = Interlocked.Exchange(ref _lockStream, null);
        if (stream == null)
        {
            return;
        }

        try
        {
            stream.Dispose();
        }
        catch
        {
            // Ignore stream close errors during teardown.
        }

        try
        {
            if (Directory.Exists(DirectoryPath)
                && StoragePathProtection.IsStrictlyInsideRoot(RootTempDirectory, DirectoryPath)
                && !StoragePathProtection.IsProtectedPath(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
        }
        catch
        {
            // Leave temporarily locked directories for stale cleanup.
        }
    }
}

public sealed class TempStorageRouter : IDisposable
{
    private const string EnvTempDirs = "ASSETSTUDIO_TEMP_DIRS";
    private const string EnvTempDir = "ASSETSTUDIO_TEMP_DIR";
    private const string EnvCacheDir = "ASSETSTUDIO_CACHE_DIR";
    private const string EnvDiskCacheBudgetMb = "ASSETSTUDIO_DISK_CACHE_BUDGET_MB";
    private const string TempOwnerKind = "temp";
    private const string SpilloverFolderName = "AssetStudioTemp";

    private static readonly TempStorageRouter s_default = new();

    private readonly struct ValidatedRootCacheKey : IEquatable<ValidatedRootCacheKey>
    {
        public readonly string NormalizedRoot;
        public readonly string SafeSubFolder;
        public readonly bool SkipOwnerMarker;
        public readonly long ConfigGeneration;

        public ValidatedRootCacheKey(string normalizedRoot, string? safeSubFolder, bool skipOwnerMarker, long configGeneration)
        {
            NormalizedRoot = normalizedRoot;
            SafeSubFolder = safeSubFolder ?? string.Empty;
            SkipOwnerMarker = skipOwnerMarker;
            ConfigGeneration = configGeneration;
        }

        public bool Equals(ValidatedRootCacheKey other)
            => ConfigGeneration == other.ConfigGeneration
               && SkipOwnerMarker == other.SkipOwnerMarker
               && string.Equals(NormalizedRoot, other.NormalizedRoot, StoragePathProtection.PathComparison)
               && string.Equals(SafeSubFolder, other.SafeSubFolder, StoragePathProtection.PathComparison);

        public override bool Equals(object? obj) => obj is ValidatedRootCacheKey other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(
                StoragePathProtection.PathComparer.GetHashCode(NormalizedRoot),
                StoragePathProtection.PathComparer.GetHashCode(SafeSubFolder),
                SkipOwnerMarker,
                ConfigGeneration);
    }

    private sealed class CachedDriveFreeSpace
    {
        public readonly string NormalizedRoot;
        public readonly long AvailableFreeBytes;

        public CachedDriveFreeSpace(string normalizedRoot, long availableFreeBytes)
        {
            NormalizedRoot = normalizedRoot;
            AvailableFreeBytes = availableFreeBytes;
        }
    }

    private sealed class DriveSpaceCacheSnapshot
    {
        public readonly long CapturedTimestamp;
        public readonly CachedDriveFreeSpace[] Drives;

        public DriveSpaceCacheSnapshot(long capturedTimestamp, CachedDriveFreeSpace[] drives)
        {
            CapturedTimestamp = capturedTimestamp;
            Drives = drives;
        }
    }

    private static readonly long s_driveSpaceCacheTtlTicks = Math.Max(1L, Stopwatch.Frequency / 2);

    private readonly object _gate = new();
    private readonly AsyncLocal<Func<string, long?>?> _scopedFreeSpaceProbe = new();
    private readonly Dictionary<string, int> _protectedRootRefCounts = new(StoragePathProtection.PathComparer);
    private readonly ConcurrentDictionary<ValidatedRootCacheKey, string> _validatedRootCache = new();
    private DriveSpaceCacheSnapshot? _driveSpaceCache;
    private StorageBudgetOptions _options = StorageBudgetOptions.Default;
    private bool _hasExplicitBudgetOverride;
    private long _configGeneration;
    private Func<string, long?>? _freeSpaceProbe;
    private bool _disposed;

    public static TempStorageRouter Default => s_default;

    public Func<string, long?>? FreeSpaceProbe
    {
        get => Volatile.Read(ref _freeSpaceProbe);
        set => Volatile.Write(ref _freeSpaceProbe, value);
    }

    public void Configure(StorageBudgetOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            _options = options;
            _hasExplicitBudgetOverride = true;
            _configGeneration++;
            _validatedRootCache.Clear();
            Volatile.Write(ref _driveSpaceCache, null);
        }
    }

    public StorageBudgetOptions GetCurrentOptions()
    {
        StorageBudgetOptions current;
        bool hasExplicitBudget;
        lock (_gate)
        {
            current = _options;
            hasExplicitBudget = _hasExplicitBudgetOverride;
        }

        if (!hasExplicitBudget && TryReadEnvBudgetBytes(out long envBudgetBytes))
        {
            current = current with { MaxTotalDiskCacheBytes = envBudgetBytes };
        }

        if (string.IsNullOrWhiteSpace(current.PrimaryCacheRoot))
        {
            string? envCacheDir = ReadNonEmptyEnv(EnvCacheDir);
            if (envCacheDir != null)
            {
                current = current with { PrimaryCacheRoot = envCacheDir };
            }
        }

        return current;
    }

    public void RegisterProtectedRoot(string path)
    {
        string normalized = StoragePathProtection.NormalizeFullPath(path);
        lock (_gate)
        {
            if (_protectedRootRefCounts.TryGetValue(normalized, out int count))
            {
                _protectedRootRefCounts[normalized] = count + 1;
            }
            else
            {
                _protectedRootRefCounts[normalized] = 1;
            }

            _configGeneration++;
            _validatedRootCache.Clear();
        }
    }

    public void UnregisterProtectedRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalized;
        try
        {
            normalized = StoragePathProtection.NormalizeFullPath(path);
        }
        catch
        {
            return;
        }

        lock (_gate)
        {
            if (!_protectedRootRefCounts.TryGetValue(normalized, out int count))
            {
                return;
            }

            if (count <= 1)
            {
                _protectedRootRefCounts.Remove(normalized);
            }
            else
            {
                _protectedRootRefCounts[normalized] = count - 1;
            }

            _configGeneration++;
            _validatedRootCache.Clear();
        }
    }

    public IReadOnlyList<string> GetProtectedRoots()
    {
        lock (_gate)
        {
            return _protectedRootRefCounts.Count == 0
                ? Array.Empty<string>()
                : _protectedRootRefCounts.Keys.ToArray();
        }
    }

    public IDisposable BeginScopedFreeSpaceProbe(Func<string, long?> probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        Func<string, long?>? previous = _scopedFreeSpaceProbe.Value;
        _scopedFreeSpaceProbe.Value = probe;
        return new ScopedAction(() => _scopedFreeSpaceProbe.Value = previous);
    }

    public bool TryGetAvailableFreeSpace(string path, out long availableBytes)
    {
        availableBytes = 0;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        Func<string, long?>? probe = _scopedFreeSpaceProbe.Value ?? Volatile.Read(ref _freeSpaceProbe);
        try
        {
            long? result = probe != null ? probe(path) : ProbeDriveFreeSpaceCached(path);
            if (result is long bytes && bytes >= 0)
            {
                availableBytes = bytes;
                return true;
            }

            return false;
        }
        catch
        {
            Volatile.Write(ref _driveSpaceCache, null);
            return false;
        }
    }

    internal void InvalidateDriveSpaceCache()
    {
        Volatile.Write(ref _driveSpaceCache, null);
    }

    public string ResolveCacheRoot(string? categoryFolder = null)
    {
        StorageBudgetOptions options = GetCurrentOptions();
        string? baseRoot = !string.IsNullOrWhiteSpace(options.PrimaryCacheRoot)
            ? options.PrimaryCacheRoot
            : StoragePathProtection.TryGetDefaultAppDataAssetStudioRoot();

        if (string.IsNullOrWhiteSpace(baseRoot))
        {
            baseRoot = Path.Combine(Path.GetTempPath(), "AssetStudio");
        }

        string normalized = StoragePathProtection.NormalizeFullPath(baseRoot);
        return string.IsNullOrWhiteSpace(categoryFolder)
            ? normalized
            : Path.Combine(normalized, SanitizeSegment(categoryFolder, "Cache"));
    }

    public string ResolveTempDirectory(
        long requiredBytes = 0,
        string? preferredRoot = null,
        string? subFolder = null,
        bool requireFreeSpace = true)
    {
        StorageBudgetOptions options = GetCurrentOptions();
        IReadOnlyList<string> protectedRoots = GetProtectedRoots();
        long requiredWithMargin = ComputeRequiredBytesWithMargin(requiredBytes, options.MinFreeSpaceSafetyMarginBytes, requireFreeSpace);
        string? safeSubFolder = string.IsNullOrWhiteSpace(subFolder) ? null : SanitizeRelativeSubFolder(subFolder);
        string? normalizedPreferredRoot = null;
        if (!string.IsNullOrWhiteSpace(preferredRoot))
        {
            try
            {
                normalizedPreferredRoot = StoragePathProtection.NormalizeFullPath(preferredRoot);
            }
            catch
            {
                normalizedPreferredRoot = null;
            }
        }
        var diagnostics = new List<string>();
        var seen = new HashSet<string>(StoragePathProtection.PathComparer);

        List<string> primaryCandidates = BuildPrimaryCandidates(options, preferredRoot);
        if (TrySelectCandidate(primaryCandidates, normalizedPreferredRoot, safeSubFolder, requiredWithMargin, requireFreeSpace, protectedRoots, seen, diagnostics, out string selected))
        {
            return selected;
        }

        if (options.EnableAutoTempSpillover)
        {
            List<string> spilloverCandidates = BuildFixedDriveSpilloverCandidates(seen);
            if (TrySelectCandidate(spilloverCandidates, normalizedPreferredRoot, safeSubFolder, requiredWithMargin, requireFreeSpace, protectedRoots, seen, diagnostics, out selected))
            {
                return selected;
            }
        }

        string detail = diagnostics.Count == 0
            ? "No candidate temp directories were available."
            : string.Join("; ", diagnostics);
        throw new IOException(
            $"Insufficient temp storage space for {requiredBytes} bytes (required with safety margin: {requiredWithMargin} bytes). Probed volumes: {detail}");
    }

    public bool EnsureSpaceOrSpillover(
        string currentDirectory,
        long remainingRequiredBytes,
        string? subFolder,
        out string selectedDirectory,
        out bool spilledOver)
    {
        if (string.IsNullOrWhiteSpace(currentDirectory))
        {
            selectedDirectory = ResolveTempDirectory(remainingRequiredBytes, preferredRoot: null, subFolder: subFolder, requireFreeSpace: true);
            spilledOver = true;
            return true;
        }

        StorageBudgetOptions options = GetCurrentOptions();
        long requiredWithMargin = ComputeRequiredBytesWithMargin(remainingRequiredBytes, options.MinFreeSpaceSafetyMarginBytes, requireFreeSpace: true);
        if (requiredWithMargin <= 0)
        {
            selectedDirectory = currentDirectory;
            spilledOver = false;
            return true;
        }

        if (!TryGetAvailableFreeSpace(currentDirectory, out long currentFreeBytes) || currentFreeBytes >= requiredWithMargin)
        {
            selectedDirectory = currentDirectory;
            spilledOver = false;
            return true;
        }

        InvalidateDriveSpaceCache();
        selectedDirectory = ResolveTempDirectory(remainingRequiredBytes, preferredRoot: null, subFolder: subFolder, requireFreeSpace: true);
        string normalizedCurrent;
        string normalizedSelected;
        try
        {
            normalizedCurrent = StoragePathProtection.NormalizeFullPath(currentDirectory);
            normalizedSelected = StoragePathProtection.NormalizeFullPath(selectedDirectory);
        }
        catch
        {
            spilledOver = true;
            return true;
        }

        spilledOver = !string.Equals(normalizedCurrent, normalizedSelected, StoragePathProtection.PathComparison);
        return true;
    }

    public TempWorkspaceLease CreateTempWorkspace(
        string operationTag,
        long estimatedBytes = 0,
        string? preferredRoot = null)
    {
        string safeTag = SanitizeSegment(operationTag, "workspace");
        string rootTempDir = ResolveTempDirectory(
            requiredBytes: estimatedBytes,
            preferredRoot: preferredRoot,
            subFolder: null,
            requireFreeSpace: true);

        string workspacesDir = Path.Combine(rootTempDir, "workspaces");
        Directory.CreateDirectory(workspacesDir);

        string workspaceDir = Path.Combine(workspacesDir, $"{safeTag}-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspaceDir);

        string lockPath = Path.Combine(workspaceDir, $".active.{Environment.ProcessId}.lock");
        FileStream? lockStream = null;
        try
        {
            lockStream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new WorkspaceLockPayload(
                Pid: Environment.ProcessId,
                OperationTag: safeTag,
                CreatedUtc: DateTimeOffset.UtcNow));
            lockStream.Write(payload, 0, payload.Length);
            lockStream.Flush(flushToDisk: true);
            return new TempWorkspaceLease(workspaceDir, lockPath, rootTempDir, lockStream);
        }
        catch
        {
            lockStream?.Dispose();
            try
            {
                if (Directory.Exists(workspaceDir)
                    && StoragePathProtection.IsStrictlyInsideRoot(rootTempDir, workspaceDir)
                    && !StoragePathProtection.IsProtectedPath(workspaceDir))
                {
                    Directory.Delete(workspaceDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort rollback for failed workspace creation.
            }

            throw;
        }
    }

    public string ResolveTempFilePath(
        string prefix,
        string extension,
        long requiredBytes = 0,
        string? preferredRoot = null,
        string? subFolder = null)
    {
        string directory = ResolveTempDirectory(requiredBytes, preferredRoot, subFolder, requireFreeSpace: true);
        string safePrefix = SanitizeSegment(prefix, "temp");
        string normalizedExtension = NormalizeExtension(extension);
        return Path.Combine(directory, $"{safePrefix}-{Environment.ProcessId}-{Guid.NewGuid():N}{normalizedExtension}");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _protectedRootRefCounts.Clear();
            _validatedRootCache.Clear();
            Volatile.Write(ref _driveSpaceCache, null);
        }
    }

    private bool TrySelectCandidate(
        List<string> rawCandidates,
        string? normalizedPreferredRoot,
        string? safeSubFolder,
        long requiredWithMargin,
        bool requireFreeSpace,
        IReadOnlyList<string> protectedRoots,
        HashSet<string> seen,
        List<string> diagnostics,
        out string selected)
    {
        selected = string.Empty;
        long configGeneration;
        lock (_gate)
        {
            configGeneration = _configGeneration;
        }

        for (int i = 0; i < rawCandidates.Count; i++)
        {
            string raw = rawCandidates[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string normalizedRoot;
            try
            {
                normalizedRoot = StoragePathProtection.NormalizeFullPath(raw);
            }
            catch (Exception ex)
            {
                diagnostics.Add($"{raw} (invalid path: {ex.Message})");
                continue;
            }

            if (!seen.Add(normalizedRoot))
            {
                continue;
            }

            bool isCallerPreferredRoot = safeSubFolder == null
                && normalizedPreferredRoot != null
                && string.Equals(normalizedRoot, normalizedPreferredRoot, StoragePathProtection.PathComparison);
            var cacheKey = new ValidatedRootCacheKey(normalizedRoot, safeSubFolder, isCallerPreferredRoot, configGeneration);

            if (requireFreeSpace && requiredWithMargin > 0)
            {
                if (TryGetAvailableFreeSpace(normalizedRoot, out long freeBytes) && freeBytes < requiredWithMargin)
                {
                    diagnostics.Add($"{normalizedRoot} (insufficient space: {freeBytes} < {requiredWithMargin})");
                    continue;
                }
            }

            if (_validatedRootCache.TryGetValue(cacheKey, out string? cachedFinalPath))
            {
                if (Directory.Exists(cachedFinalPath))
                {
                    selected = cachedFinalPath;
                    return true;
                }

                _validatedRootCache.TryRemove(cacheKey, out _);
            }

            if (StoragePathProtection.IsFileSystemRoot(normalizedRoot))
            {
                diagnostics.Add($"{normalizedRoot} (filesystem root rejected)");
                continue;
            }

            if (StoragePathProtection.IsProtectedPath(normalizedRoot, protectedRoots))
            {
                diagnostics.Add($"{normalizedRoot} (protected path rejected)");
                continue;
            }

            if (StoragePathProtection.HasReparsePointInChain(normalizedRoot, normalizedRoot))
            {
                diagnostics.Add($"{normalizedRoot} (reparse point rejected)");
                continue;
            }

            try
            {
                if (!isCallerPreferredRoot)
                {
                    StoragePathProtection.WriteOwnershipMarker(normalizedRoot, TempOwnerKind);
                }
                string finalPath = safeSubFolder == null
                    ? normalizedRoot
                    : Path.Combine(normalizedRoot, safeSubFolder);
                Directory.CreateDirectory(finalPath);
                if (StoragePathProtection.HasReparsePointInChain(normalizedRoot, finalPath))
                {
                    diagnostics.Add($"{finalPath} (reparse point rejected)");
                    continue;
                }

                _validatedRootCache[cacheKey] = finalPath;
                selected = finalPath;
                return true;
            }
            catch (Exception ex)
            {
                _validatedRootCache.TryRemove(cacheKey, out _);
                InvalidateDriveSpaceCache();
                diagnostics.Add($"{normalizedRoot} (unwritable: {ex.Message})");
            }
        }

        return false;
    }

    private static List<string> BuildPrimaryCandidates(StorageBudgetOptions options, string? preferredRoot)
    {
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(preferredRoot))
        {
            candidates.Add(preferredRoot);
        }

        if (options.ConfiguredTempDirectories != null)
        {
            for (int i = 0; i < options.ConfiguredTempDirectories.Count; i++)
            {
                string dir = options.ConfiguredTempDirectories[i];
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    candidates.Add(dir);
                }
            }
        }

        string? envList = ReadNonEmptyEnv(EnvTempDirs);
        if (envList != null)
        {
            string[] split = envList.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < split.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(split[i]))
                {
                    candidates.Add(split[i]);
                }
            }
        }

        string? envSingle = ReadNonEmptyEnv(EnvTempDir);
        if (envSingle != null)
        {
            candidates.Add(envSingle);
        }

        string? appDataRoot = StoragePathProtection.TryGetDefaultAppDataAssetStudioRoot();
        if (appDataRoot != null)
        {
            candidates.Add(Path.Combine(appDataRoot, "Temp"));
        }

        string osTemp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(osTemp))
        {
            candidates.Add(Path.Combine(osTemp, "AssetStudio", "Temp"));
        }

        return candidates;
    }

    private List<string> BuildFixedDriveSpilloverCandidates(HashSet<string> alreadySeen)
    {
        var drives = new List<(string Path, long FreeBytes)>();
        DriveInfo[] allDrives;
        try
        {
            allDrives = DriveInfo.GetDrives();
        }
        catch
        {
            return new List<string>(0);
        }

        for (int i = 0; i < allDrives.Length; i++)
        {
            DriveInfo drive = allDrives[i];
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                string candidate = StoragePathProtection.NormalizeFullPath(
                    Path.Combine(drive.RootDirectory.FullName, SpilloverFolderName));
                if (alreadySeen.Contains(candidate))
                {
                    continue;
                }

                long freeBytes = TryGetAvailableFreeSpace(candidate, out long probedFree)
                    ? probedFree
                    : drive.AvailableFreeSpace;
                drives.Add((candidate, freeBytes));
            }
            catch
            {
                // Skip unreadable or unready drives.
            }
        }

        drives.Sort(static (a, b) => b.FreeBytes.CompareTo(a.FreeBytes));
        var result = new List<string>(drives.Count);
        for (int i = 0; i < drives.Count; i++)
        {
            result.Add(drives[i].Path);
        }

        return result;
    }

    private long? ProbeDriveFreeSpaceCached(string path)
    {
        string fullPath = StoragePathProtection.NormalizeFullPath(path);
        long now = Stopwatch.GetTimestamp();
        DriveSpaceCacheSnapshot? snapshot = Volatile.Read(ref _driveSpaceCache);
        if (snapshot == null || now - snapshot.CapturedTimestamp >= s_driveSpaceCacheTtlTicks)
        {
            DriveInfo[] drives = DriveInfo.GetDrives();
            var list = new List<CachedDriveFreeSpace>(drives.Length);
            for (int i = 0; i < drives.Length; i++)
            {
                DriveInfo drive = drives[i];
                try
                {
                    if (!drive.IsReady)
                    {
                        continue;
                    }

                    string root = StoragePathProtection.NormalizeFullPath(drive.RootDirectory.FullName);
                    list.Add(new CachedDriveFreeSpace(root, drive.AvailableFreeSpace));
                }
                catch
                {
                    // Skip unreadable or unready drives.
                }
            }

            snapshot = new DriveSpaceCacheSnapshot(now, list.ToArray());
            Volatile.Write(ref _driveSpaceCache, snapshot);
        }

        CachedDriveFreeSpace? best = null;
        int bestRootLength = -1;
        CachedDriveFreeSpace[] cachedDrives = snapshot.Drives;
        for (int i = 0; i < cachedDrives.Length; i++)
        {
            CachedDriveFreeSpace entry = cachedDrives[i];
            if (entry.NormalizedRoot.Length > bestRootLength && StoragePathProtection.IsSameOrChildPath(fullPath, entry.NormalizedRoot))
            {
                best = entry;
                bestRootLength = entry.NormalizedRoot.Length;
            }
        }

        return best?.AvailableFreeBytes;
    }

    private static long ComputeRequiredBytesWithMargin(long requiredBytes, long safetyMarginBytes, bool requireFreeSpace)
    {
        if (!requireFreeSpace)
        {
            return 0;
        }

        long baseBytes = requiredBytes > 0 ? requiredBytes : 0;
        long margin = safetyMarginBytes > 0 ? safetyMarginBytes : 0;
        if (baseBytes > long.MaxValue - margin)
        {
            return long.MaxValue;
        }

        return baseBytes + margin;
    }

    private static string? ReadNonEmptyEnv(string variableName)
    {
        string? value = Environment.GetEnvironmentVariable(variableName);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool TryReadEnvBudgetBytes(out long budgetBytes)
    {
        budgetBytes = 0;
        string? raw = ReadNonEmptyEnv(EnvDiskCacheBudgetMb);
        if (raw == null || !long.TryParse(raw, out long mb) || mb <= 0)
        {
            return false;
        }

        const long bytesPerMb = 1024L * 1024L;
        budgetBytes = mb > long.MaxValue / bytesPerMb ? long.MaxValue : mb * bytesPerMb;
        return true;
    }

    private static string SanitizeSegment(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (Array.IndexOf(invalid, c) >= 0 || c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }

        string cleaned = sb.ToString().Trim(' ', '.');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    private static string SanitizeRelativeSubFolder(string subFolder)
    {
        string[] segments = subFolder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var sanitized = new List<string>(segments.Length);
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (string.Equals(segment, ".", StringComparison.Ordinal) || string.Equals(segment, "..", StringComparison.Ordinal))
            {
                continue;
            }

            sanitized.Add(SanitizeSegment(segment, "sub"));
        }

        return sanitized.Count == 0 ? "sub" : Path.Combine(sanitized.ToArray());
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return string.Empty;
        }

        string trimmed = extension.Trim();
        string cleaned = SanitizeSegment(trimmed.TrimStart('.'), string.Empty);
        return string.IsNullOrEmpty(cleaned) ? string.Empty : "." + cleaned;
    }

    private sealed class ScopedAction : IDisposable
    {
        private Action? _onDispose;

        public ScopedAction(Action onDispose)
        {
            _onDispose = onDispose;
        }

        public void Dispose()
        {
            Action? action = Interlocked.Exchange(ref _onDispose, null);
            action?.Invoke();
        }
    }

    private sealed record WorkspaceLockPayload(int Pid, string OperationTag, DateTimeOffset CreatedUtc);
}
