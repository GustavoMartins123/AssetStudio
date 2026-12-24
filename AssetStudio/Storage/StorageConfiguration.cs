using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AssetStudio.Storage;

public sealed record StorageBudgetOptions
{
    public static StorageBudgetOptions Default { get; } = new();

    public long MaxTotalDiskCacheBytes { get; init; } = 0;
    public long DecompressedCacheBytes { get; init; } = 0;
    public long IndexCacheBytes { get; init; } = 0;
    public long PreviewCacheBytes { get; init; } = 0;
    public long ThumbnailCacheBytes { get; init; } = 0;
    public long ShaderCacheBytes { get; init; } = 0;
    public long TempCacheBytes { get; init; } = 0;
    public double HighWaterRatio { get; init; } = 0.85;
    public double LowWaterRatio { get; init; } = 0.70;
    public long MinFreeSpaceSafetyMarginBytes { get; init; } = 0;
    public TimeSpan StaleTempMinAge { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan ExpiredCheckpointMaxAge { get; init; } = TimeSpan.FromDays(7);
    public string? PrimaryCacheRoot { get; init; }
    public IReadOnlyList<string> ConfiguredTempDirectories { get; init; } = Array.Empty<string>();
    public bool EnableAutoTempSpillover { get; init; } = true;
    public bool EnableAutomaticCleanup { get; init; } = true;
}

public static class StoragePathProtection
{
    public const string OwnerMarkerFileName = ".assetstudio-storage-owner.json";

    private const int OwnerMarkerSchemaVersion = 1;
    private const string ProductName = "AssetStudio";

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly StringComparison s_pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static readonly HashSet<string> s_protectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "avalonia-settings.json",
        "workspace-productivity.json",
        "session-recovery.json",
        "multi-session-recovery.json",
        "batch-export-manifest.json",
        "projects.db",
        "projects.db-wal",
        "projects.db-shm",
        "projects.db-journal",
        ".install-journal.json",
        ".assetstudio-tx"
    };

    private static readonly HashSet<string> s_protectedDirectorySegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "MigrationBackups",
        "CorruptSettingsBackups",
        "EditTransactions",
        "ProjectManager",
        "presets",
        "Decryption"
    };

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static string NormalizeFullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must not be null or whitespace.", nameof(path));
        }

        if (path.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Path must not contain embedded NUL characters.", nameof(path));
        }

        string canonical = CanonicalizeExtendedPrefix(path);
        string full = Path.GetFullPath(canonical);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, s_pathComparison))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static bool IsFileSystemRoot(string normalizedPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return true;
        }

        string? root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(root))
        {
            return true;
        }

        string trimmedCandidate = normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(trimmedCandidate, trimmedRoot, s_pathComparison);
    }

    public static bool HasReparsePointInChain(string rootPath, string targetPath)
    {
        string normalizedTarget;
        try
        {
            normalizedTarget = NormalizeFullPath(targetPath);
        }
        catch
        {
            return true;
        }

        if (HasReparsePointFromFileSystemRoot(normalizedTarget))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            string normalizedRoot;
            try
            {
                normalizedRoot = NormalizeFullPath(rootPath);
            }
            catch
            {
                return true;
            }

            if (!IsSameOrChildPath(normalizedTarget, normalizedRoot)
                && HasReparsePointFromFileSystemRoot(normalizedRoot))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsStrictlyInsideRoot(string rootPath, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        if (ContainsTraversalSegment(candidatePath))
        {
            return false;
        }

        string normalizedRoot;
        string normalizedCandidate;
        try
        {
            normalizedRoot = NormalizeFullPath(rootPath);
            normalizedCandidate = NormalizeFullPath(candidatePath);
        }
        catch
        {
            return false;
        }

        if (IsFileSystemRoot(normalizedCandidate))
        {
            return false;
        }

        if (string.Equals(normalizedRoot, normalizedCandidate, s_pathComparison))
        {
            return false;
        }

        string rootWithSeparator = AppendTrailingSeparator(normalizedRoot);
        if (!normalizedCandidate.StartsWith(rootWithSeparator, s_pathComparison))
        {
            return false;
        }

        return !HasReparsePointInChain(normalizedRoot, normalizedCandidate);
    }

    public static bool IsProtectedPath(string candidatePath, IEnumerable<string>? additionalProtectedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return true;
        }

        string normalizedCandidate;
        try
        {
            normalizedCandidate = NormalizeFullPath(candidatePath);
        }
        catch
        {
            return true;
        }

        if (IsDeviceNamespacePath(normalizedCandidate) || IsFileSystemRoot(normalizedCandidate))
        {
            return true;
        }

        string fileName = Path.GetFileName(normalizedCandidate);
        if (!string.IsNullOrEmpty(fileName))
        {
            if (s_protectedFileNames.Contains(fileName)
                || fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".wal.json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (HasProtectedDirectorySegment(normalizedCandidate))
        {
            return true;
        }

        string? appDataRoot = TryGetDefaultAppDataAssetStudioRoot();
        if (appDataRoot != null && IsSameOrAncestorPath(normalizedCandidate, appDataRoot))
        {
            return true;
        }

        if (additionalProtectedRoots != null)
        {
            foreach (string rawProtected in additionalProtectedRoots)
            {
                if (string.IsNullOrWhiteSpace(rawProtected))
                {
                    continue;
                }

                string normalizedProtected;
                try
                {
                    normalizedProtected = NormalizeFullPath(rawProtected);
                }
                catch
                {
                    return true;
                }

                if (IsSameOrChildPath(normalizedCandidate, normalizedProtected)
                    || IsSameOrChildPath(normalizedProtected, normalizedCandidate))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool ContainsProtectedDescendant(
        string directoryPath,
        IEnumerable<string>? additionalProtectedRoots = null)
    {
        string normalizedRoot;
        try
        {
            normalizedRoot = NormalizeFullPath(directoryPath);
        }
        catch
        {
            return true;
        }

        if (IsProtectedPath(normalizedRoot, additionalProtectedRoots))
        {
            return true;
        }

        if (!Directory.Exists(normalizedRoot))
        {
            return false;
        }

        var stack = new Stack<string>();
        stack.Push(normalizedRoot);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current);
            }
            catch
            {
                return true;
            }

            foreach (string entry in entries)
            {
                if (IsReparsePointPath(entry) || IsProtectedPath(entry, additionalProtectedRoots))
                {
                    return true;
                }

                try
                {
                    FileAttributes attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        stack.Push(entry);
                    }
                }
                catch
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static void WriteOwnershipMarker(string rootDirectory, string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            throw new ArgumentException("Ownership kind must not be empty.", nameof(kind));
        }

        string normalizedRoot = NormalizeFullPath(rootDirectory);
        if (IsDeviceNamespacePath(normalizedRoot) || IsFileSystemRoot(normalizedRoot))
        {
            throw new InvalidOperationException($"Refusing to write storage ownership marker at invalid or root path '{normalizedRoot}'.");
        }

        if (HasReparsePointInChain(normalizedRoot, normalizedRoot))
        {
            throw new IOException($"Refusing to write storage ownership marker into reparse point chain '{normalizedRoot}'.");
        }

        Directory.CreateDirectory(normalizedRoot);
        if (HasReparsePointInChain(normalizedRoot, normalizedRoot))
        {
            throw new IOException($"Refusing to write storage ownership marker into reparse point '{normalizedRoot}'.");
        }

        if (TryReadOwnershipMarker(normalizedRoot, out OwnershipMarkerPayload? existingMarker))
        {
            if (string.Equals(existingMarker!.Kind, kind, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            throw new InvalidOperationException(
                $"Refusing to overwrite storage ownership marker kind '{existingMarker.Kind}' with conflicting kind '{kind}' at '{normalizedRoot}'.");
        }

        var marker = new OwnershipMarkerPayload(
            SchemaVersion: OwnerMarkerSchemaVersion,
            Product: ProductName,
            Kind: kind,
            CreatedUtc: DateTimeOffset.UtcNow,
            Pid: Environment.ProcessId);

        string markerPath = Path.Combine(normalizedRoot, OwnerMarkerFileName);
        string tempPath = Path.Combine(normalizedRoot, $"{OwnerMarkerFileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(marker, s_jsonOptions);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(utf8, 0, utf8.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, markerPath, overwrite: true);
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
                // Best-effort cleanup of marker temp file.
            }
        }
    }

    public static bool HasValidOwnershipMarker(string rootDirectory, string? expectedKind = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            return false;
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = NormalizeFullPath(rootDirectory);
        }
        catch
        {
            return false;
        }

        if (!TryReadOwnershipMarker(normalizedRoot, out OwnershipMarkerPayload? payload))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedKind)
            && !string.Equals(payload!.Kind, expectedKind, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool TryReadOwnershipMarker(string normalizedRoot, out OwnershipMarkerPayload? payload)
    {
        payload = null;
        if (!Directory.Exists(normalizedRoot) || IsReparsePointPath(normalizedRoot))
        {
            return false;
        }

        string markerPath = Path.Combine(normalizedRoot, OwnerMarkerFileName);
        if (!File.Exists(markerPath) || IsReparsePointPath(markerPath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            OwnershipMarkerPayload? parsed = JsonSerializer.Deserialize<OwnershipMarkerPayload>(stream, s_jsonOptions);
            if (parsed == null
                || parsed.SchemaVersion != OwnerMarkerSchemaVersion
                || !string.Equals(parsed.Product, ProductName, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(parsed.Kind))
            {
                return false;
            }

            payload = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSameOrChildPath(string normalizedCandidate, string normalizedRoot)
    {
        if (string.Equals(normalizedCandidate, normalizedRoot, s_pathComparison))
        {
            return true;
        }

        return normalizedCandidate.StartsWith(AppendTrailingSeparator(normalizedRoot), s_pathComparison);
    }

    public static bool IsSameOrAncestorPath(string normalizedCandidate, string normalizedTarget)
        => IsSameOrChildPath(normalizedTarget, normalizedCandidate);

    internal static StringComparer PathComparer => s_pathComparer;
    internal static StringComparison PathComparison => s_pathComparison;

    private static readonly Lazy<string?> s_cachedDefaultAppDataAssetStudioRoot = new(ComputeDefaultAppDataAssetStudioRoot);

    internal static string? TryGetDefaultAppDataAssetStudioRoot() => s_cachedDefaultAppDataAssetStudioRoot.Value;

    private static string? ComputeDefaultAppDataAssetStudioRoot()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return null;
            }

            return NormalizeFullPath(Path.Combine(localAppData, ProductName));
        }
        catch
        {
            return null;
        }
    }

    private static string AppendTrailingSeparator(string normalizedRoot)
    {
        char sep = Path.DirectorySeparatorChar;
        if (normalizedRoot.EndsWith(sep) || normalizedRoot.EndsWith(Path.AltDirectorySeparatorChar))
        {
            return normalizedRoot;
        }

        return normalizedRoot + sep;
    }

    private static bool ContainsTraversalSegment(string rawPath)
    {
        string[] segments = rawPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            if (string.Equals(segments[i], "..", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasProtectedDirectorySegment(string normalizedPath)
    {
        string[] segments = normalizedPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (s_protectedDirectorySegments.Contains(segment))
            {
                return true;
            }

            if (string.Equals(segment, "Updates", StringComparison.OrdinalIgnoreCase)
                && i + 1 < segments.Length
                && (string.Equals(segments[i + 1], "backups", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segments[i + 1], "apply", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static string CanonicalizeExtendedPrefix(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        string normalizedSeparators = path.Replace('/', '\\');
        if (normalizedSeparators.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || normalizedSeparators.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + normalizedSeparators[8..];
        }

        if (normalizedSeparators.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)
            || normalizedSeparators.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase))
        {
            string tail = normalizedSeparators[4..];
            if (tail.Length >= 2 && char.IsAsciiLetter(tail[0]) && tail[1] == ':'
                && (tail.Length == 2 || tail[2] == '\\'))
            {
                return tail.Length == 2 ? tail + @"\" : tail;
            }
        }

        return path;
    }

    private static bool IsDeviceNamespacePath(string normalizedPath)
        => OperatingSystem.IsWindows()
           && (normalizedPath.StartsWith(@"\\?\", StringComparison.Ordinal)
               || normalizedPath.StartsWith(@"\\.\", StringComparison.Ordinal));

    private static bool HasReparsePointFromFileSystemRoot(string normalizedPath)
    {
        string? fsRoot = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(fsRoot))
        {
            return true;
        }

        string current = fsRoot;
        if (IsReparsePointPath(current))
        {
            return true;
        }

        if (string.Equals(normalizedPath, current, s_pathComparison))
        {
            return false;
        }

        string relative = Path.GetRelativePath(current, normalizedPath);
        if (string.IsNullOrEmpty(relative) || string.Equals(relative, ".", StringComparison.Ordinal))
        {
            return false;
        }

        string[] segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            if (IsOsSystemRootSymlink(current))
            {
                continue;
            }

            if (IsReparsePointPath(current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOsSystemRootSymlink(string path)
        => OperatingSystem.IsMacOS()
           && (string.Equals(path, "/var", StringComparison.Ordinal)
               || string.Equals(path, "/tmp", StringComparison.Ordinal)
               || string.Equals(path, "/etc", StringComparison.Ordinal));

    private static bool IsReparsePointPath(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                return !string.IsNullOrEmpty(new DirectoryInfo(path).LinkTarget);
            }

            return !string.IsNullOrEmpty(new FileInfo(path).LinkTarget);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private sealed record OwnershipMarkerPayload(
        int SchemaVersion,
        string Product,
        string Kind,
        DateTimeOffset CreatedUtc,
        int Pid);
}
