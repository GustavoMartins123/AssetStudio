#nullable enable
using System;
using System.IO;

namespace AssetStudio.Security;

public enum SafePathRejectionReason
{
    None = 0,
    Empty = 1,
    ControlCharacter = 2,
    MixedSeparators = 3,
    RepeatedSeparator = 4,
    RootedOrDriveQualified = 5,
    UncOrDevicePath = 6,
    TraversalSegment = 7,
    InvalidCharacter = 8,
    TrailingDotOrWhitespace = 9,
    ReservedDeviceName = 10,
    DirectoryEntry = 11,
    EscapesRoot = 12,
    SymlinkOrReparsePoint = 13,
    SizeBudgetExceeded = 14,
    CompressionRatioExceeded = 15
}

/// <summary>
/// Fail-closed, zero-allocation-friendly security guard for archive entry paths, export destinations,
/// symbolic link / reparse-point containment, and decompression ratio budgets.
/// </summary>
public static class SafePathGuard
{
    public const long DefaultMinBytesForRatioCheck = 4096;
    public const double DefaultMaxCompressionRatio = 100.0;

    /// <summary>
    /// Validates a relative archive or export entry path without heap allocations.
    /// Rejects empty/whitespace paths, NUL and control characters, UNC/device prefixes,
    /// rooted or Windows drive-letter paths, directory traversal segments, repeated separators,
    /// mixed forward/backslash separators (by default), trailing dots/spaces, invalid characters,
    /// and Windows reserved device names.
    /// </summary>
    public static bool TryValidateRelativeEntryPath(
        ReadOnlySpan<char> entryPath,
        out SafePathRejectionReason reason,
        bool allowMixedSeparators = false,
        bool allowTrailingDirectorySeparator = false)
    {
        reason = SafePathRejectionReason.None;

        if (entryPath.IsEmpty)
        {
            reason = SafePathRejectionReason.Empty;
            return false;
        }

        bool sawNonWhitespace = false;
        for (int i = 0; i < entryPath.Length; i++)
        {
            char ch = entryPath[i];
            if (ch < 0x20 || ch == 0x7F)
            {
                reason = SafePathRejectionReason.ControlCharacter;
                return false;
            }

            if (!char.IsWhiteSpace(ch))
            {
                sawNonWhitespace = true;
            }
        }

        if (!sawNonWhitespace)
        {
            reason = SafePathRejectionReason.Empty;
            return false;
        }

        if (char.IsWhiteSpace(entryPath[0]) || char.IsWhiteSpace(entryPath[^1]))
        {
            reason = SafePathRejectionReason.TrailingDotOrWhitespace;
            return false;
        }

        if (HasUncOrDevicePrefix(entryPath))
        {
            reason = SafePathRejectionReason.UncOrDevicePath;
            return false;
        }

        if (entryPath[0] == '/' || entryPath[0] == '\\')
        {
            reason = SafePathRejectionReason.RootedOrDriveQualified;
            return false;
        }

        if (HasDriveLetterPrefix(entryPath))
        {
            reason = SafePathRejectionReason.RootedOrDriveQualified;
            return false;
        }

        ReadOnlySpan<char> effectivePath = entryPath;
        bool endsWithSep = effectivePath[^1] == '/' || effectivePath[^1] == '\\';
        if (endsWithSep)
        {
            if (!allowTrailingDirectorySeparator)
            {
                reason = SafePathRejectionReason.DirectoryEntry;
                return false;
            }

            effectivePath = effectivePath[..^1];
            if (effectivePath.IsEmpty)
            {
                reason = SafePathRejectionReason.RootedOrDriveQualified;
                return false;
            }
        }

        bool sawForward = false;
        bool sawBack = false;
        int segmentStart = 0;

        for (int i = 0; i <= effectivePath.Length; i++)
        {
            bool atEnd = i == effectivePath.Length;
            char ch = atEnd ? '\0' : effectivePath[i];
            bool isSep = !atEnd && (ch == '/' || ch == '\\');

            if (isSep)
            {
                if (ch == '/')
                {
                    sawForward = true;
                }
                else
                {
                    sawBack = true;
                }

                if (!allowMixedSeparators && sawForward && sawBack)
                {
                    reason = SafePathRejectionReason.MixedSeparators;
                    return false;
                }
            }

            if (isSep || atEnd)
            {
                int segmentLength = i - segmentStart;
                if (segmentLength == 0)
                {
                    reason = SafePathRejectionReason.RepeatedSeparator;
                    return false;
                }

                ReadOnlySpan<char> segment = effectivePath.Slice(segmentStart, segmentLength);
                if (!TryValidateSegment(segment, out reason))
                {
                    return false;
                }

                segmentStart = i + 1;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates a single path segment without heap allocations.
    /// </summary>
    public static bool TryValidateSegment(ReadOnlySpan<char> segment, out SafePathRejectionReason reason)
    {
        reason = SafePathRejectionReason.None;

        if (segment.IsEmpty)
        {
            reason = SafePathRejectionReason.RepeatedSeparator;
            return false;
        }

        if ((segment.Length == 1 && segment[0] == '.')
            || (segment.Length == 2 && segment[0] == '.' && segment[1] == '.'))
        {
            reason = SafePathRejectionReason.TraversalSegment;
            return false;
        }

        if (char.IsWhiteSpace(segment[0]) || char.IsWhiteSpace(segment[^1]) || segment[^1] == '.')
        {
            reason = SafePathRejectionReason.TrailingDotOrWhitespace;
            return false;
        }

        for (int i = 0; i < segment.Length; i++)
        {
            char ch = segment[i];
            if (ch < 0x20 || ch == 0x7F)
            {
                reason = SafePathRejectionReason.ControlCharacter;
                return false;
            }

            if (ch == ':')
            {
                reason = SafePathRejectionReason.RootedOrDriveQualified;
                return false;
            }

            if (ch is '<' or '>' or '"' or '|' or '?' or '*')
            {
                reason = SafePathRejectionReason.InvalidCharacter;
                return false;
            }
        }

        if (IsWindowsReservedDeviceName(segment))
        {
            reason = SafePathRejectionReason.ReservedDeviceName;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Zero-allocation check for reserved Windows DOS device names (CON, PRN, AUX, NUL,
    /// COM1-COM9, LPT1-LPT9, and superscript digits U+00B9/U+00B2/U+00B3) with or without extension.
    /// </summary>
    public static bool IsWindowsReservedDeviceName(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty)
        {
            return false;
        }

        int dotIndex = segment.IndexOf('.');
        ReadOnlySpan<char> stem = (dotIndex >= 0 ? segment.Slice(0, dotIndex) : segment).Trim();
        if (stem.Length < 3 || stem.Length > 4)
        {
            return false;
        }

        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        char last = stem[3];
        bool isDeviceDigit = (last >= '1' && last <= '9') || last is '\u00B9' or '\u00B2' or '\u00B3';
        if (!isDeviceDigit)
        {
            return false;
        }

        ReadOnlySpan<char> prefix = stem.Slice(0, 3);
        return prefix.Equals("COM", StringComparison.OrdinalIgnoreCase)
            || prefix.Equals("LPT", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates and normalizes a relative entry path into canonical forward-slash form.
    /// Returns the original string instance when no backslashes require replacement.
    /// </summary>
    public static bool TryNormalizeRelativeEntryPath(
        string? entryPath,
        out string normalizedPosixPath,
        out SafePathRejectionReason reason,
        out string? error,
        bool allowMixedSeparators = false)
    {
        normalizedPosixPath = string.Empty;
        error = null;

        if (entryPath == null)
        {
            reason = SafePathRejectionReason.Empty;
            error = FormatRejectionMessage(null, reason);
            return false;
        }

        if (!TryValidateRelativeEntryPath(entryPath.AsSpan(), out reason, allowMixedSeparators, allowTrailingDirectorySeparator: false))
        {
            error = FormatRejectionMessage(entryPath, reason);
            return false;
        }

        normalizedPosixPath = entryPath.IndexOf('\\') >= 0
            ? entryPath.Replace('\\', '/')
            : entryPath;
        return true;
    }

    /// <summary>
    /// Validates and normalizes a relative entry path, throwing <see cref="InvalidDataException"/> on violation.
    /// </summary>
    public static string NormalizeRelativeEntryPath(string? entryPath, bool allowMixedSeparators = false)
    {
        if (!TryNormalizeRelativeEntryPath(entryPath, out string normalized, out _, out string? error, allowMixedSeparators))
        {
            throw new InvalidDataException(error ?? "Unsafe relative entry path.");
        }

        return normalized;
    }

    /// <summary>
    /// Resolves <paramref name="relativeEntryPath"/> beneath <paramref name="rootDirectory"/>, enforcing
    /// strict relative entry validation, root containment, and symlink/reparse-point escape detection
    /// across all parent directories and the final destination.
    /// </summary>
    public static bool TryResolveSafePath(
        string rootDirectory,
        string? relativeEntryPath,
        out string resolvedFullPath,
        out SafePathRejectionReason reason,
        out string? error,
        bool allowMixedSeparators = false,
        bool validateNoReparsePointEscape = true,
        bool? caseSensitive = null,
        Func<string, SymlinkProbeResult>? linkProbe = null)
    {
        resolvedFullPath = string.Empty;
        reason = SafePathRejectionReason.None;
        error = null;

        if (string.IsNullOrWhiteSpace(rootDirectory) || ContainsControlCharacters(rootDirectory.AsSpan()))
        {
            reason = SafePathRejectionReason.ControlCharacter;
            error = "Root directory is required and cannot contain control characters.";
            return false;
        }

        if (!TryNormalizeRelativeEntryPath(relativeEntryPath, out string normalizedPosix, out reason, out error, allowMixedSeparators))
        {
            return false;
        }

        string fullRoot;
        string candidate;
        try
        {
            fullRoot = Path.GetFullPath(rootDirectory);
            string nativeRelative = Path.DirectorySeparatorChar == '/'
                ? normalizedPosix
                : normalizedPosix.Replace('/', Path.DirectorySeparatorChar);
            candidate = Path.GetFullPath(Path.Combine(fullRoot, nativeRelative));
        }
        catch (Exception ex)
        {
            reason = SafePathRejectionReason.InvalidCharacter;
            error = $"Failed to resolve relative path '{relativeEntryPath}': {ex.Message}";
            return false;
        }

        if (!SafePathValidator.IsPathWithinRoot(fullRoot, candidate, allowEqualToRoot: false, caseSensitive: caseSensitive))
        {
            reason = SafePathRejectionReason.EscapesRoot;
            error = $"Relative path '{relativeEntryPath}' escapes root directory '{fullRoot}'.";
            return false;
        }

        if (validateNoReparsePointEscape
            && !TryValidateNoReparsePointEscape(
                fullRoot,
                candidate,
                out error,
                allowEqualToRoot: false,
                caseSensitive: caseSensitive,
                linkProbe: linkProbe))
        {
            reason = SafePathRejectionReason.SymlinkOrReparsePoint;
            return false;
        }

        resolvedFullPath = candidate;
        return true;
    }

    /// <summary>
    /// Resolves <paramref name="relativeEntryPath"/> beneath <paramref name="rootDirectory"/>,
    /// throwing <see cref="ArgumentException"/> for an invalid root or <see cref="InvalidDataException"/>
    /// for any unsafe path or reparse-point escape.
    /// </summary>
    public static string ResolveSafePath(
        string rootDirectory,
        string? relativeEntryPath,
        bool allowMixedSeparators = false,
        bool validateNoReparsePointEscape = true,
        bool? caseSensitive = null,
        Func<string, SymlinkProbeResult>? linkProbe = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || ContainsControlCharacters(rootDirectory.AsSpan()))
        {
            throw new ArgumentException("Root directory is required and cannot contain control characters.", nameof(rootDirectory));
        }

        if (!TryResolveSafePath(
                rootDirectory,
                relativeEntryPath,
                out string resolvedFullPath,
                out _,
                out string? error,
                allowMixedSeparators,
                validateNoReparsePointEscape,
                caseSensitive,
                linkProbe))
        {
            throw new InvalidDataException(error ?? $"Unsafe path '{relativeEntryPath}'.");
        }

        return resolvedFullPath;
    }

    /// <summary>
    /// Verifies that <paramref name="targetPath"/> stays strictly within <paramref name="rootDirectory"/>
    /// and that no component from <paramref name="rootDirectory"/> through <paramref name="targetPath"/>
    /// traverses a symbolic link, directory junction, or opaque NTFS reparse point escaping the root.
    /// </summary>
    public static bool TryValidateNoReparsePointEscape(
        string rootDirectory,
        string targetPath,
        out string? error,
        bool allowEqualToRoot = false,
        bool? caseSensitive = null,
        Func<string, SymlinkProbeResult>? linkProbe = null)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(rootDirectory) || ContainsControlCharacters(rootDirectory.AsSpan()))
        {
            error = "Root directory is required and cannot contain control characters.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(targetPath) || ContainsControlCharacters(targetPath.AsSpan()))
        {
            error = "Target path is required and cannot contain control characters.";
            return false;
        }

        string fullRoot;
        string fullTarget;
        try
        {
            fullRoot = NormalizeFullPath(rootDirectory);
            fullTarget = NormalizeFullPath(targetPath);
        }
        catch (Exception ex)
        {
            error = $"Invalid path syntax: {ex.Message}";
            return false;
        }

        Func<string, SymlinkProbeResult> effectiveProbe = linkProbe
            ?? (path => ProbeFileSystemWithReparsePointCheck(path, fullRoot, caseSensitive));

        return SafePathValidator.TryValidateTargetWithinRoot(
            fullRoot,
            fullTarget,
            out error,
            linkProbe: effectiveProbe,
            allowEqualToRoot: allowEqualToRoot,
            caseSensitive: caseSensitive);
    }

    /// <summary>
    /// Validates symlink and reparse-point containment under <paramref name="rootDirectory"/>,
    /// throwing <see cref="InvalidDataException"/> on violation.
    /// </summary>
    public static void ValidateNoReparsePointEscape(
        string rootDirectory,
        string targetPath,
        bool allowEqualToRoot = false,
        bool? caseSensitive = null,
        Func<string, SymlinkProbeResult>? linkProbe = null)
    {
        if (!TryValidateNoReparsePointEscape(
                rootDirectory,
                targetPath,
                out string? error,
                allowEqualToRoot,
                caseSensitive,
                linkProbe))
        {
            throw new InvalidDataException(error ?? $"Blocked reparse-point or root escape for '{targetPath}'.");
        }
    }

    /// <summary>
    /// Validates a destination file path before creating or writing to it under an optional root directory.
    /// Rejects control characters, Windows reserved device names, symbolic links, and opaque reparse points
    /// on the destination file and (when <paramref name="rootDirectory"/> is supplied) every parent directory
    /// between <paramref name="rootDirectory"/> and <paramref name="destinationPath"/>.
    /// </summary>
    public static void ValidateWritableOutputPath(
        string destinationPath,
        string? rootDirectory = null,
        Func<string, SymlinkProbeResult>? linkProbe = null)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("Destination file path is required.", nameof(destinationPath));
        }

        if (ContainsControlCharacters(destinationPath.AsSpan()))
        {
            throw new InvalidDataException("Destination path contains NUL or control characters.");
        }

        string fullDestination;
        try
        {
            fullDestination = NormalizeFullPath(destinationPath);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Invalid destination path '{destinationPath}': {ex.Message}", ex);
        }

        string fileName = Path.GetFileName(fullDestination);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new InvalidDataException($"Destination path '{destinationPath}' does not specify a file name.");
        }

        if (IsWindowsReservedDeviceName(fileName.AsSpan()))
        {
            throw new InvalidDataException($"Destination path '{destinationPath}' targets reserved Windows device name '{fileName}'.");
        }

        if (!string.IsNullOrWhiteSpace(rootDirectory))
        {
            ValidateNoReparsePointEscape(
                rootDirectory,
                fullDestination,
                allowEqualToRoot: false,
                caseSensitive: null,
                linkProbe: linkProbe);
        }

        SymlinkProbeResult leafProbe = linkProbe != null
            ? linkProbe(fullDestination)
            : ProbeFileSystemEntryStrict(fullDestination);
        if (leafProbe.ResolutionFailed || leafProbe.IsLink)
        {
            throw new InvalidDataException($"Refusing to write through symbolic link or reparse point '{fullDestination}'.");
        }
    }

    /// <summary>
    /// Validates that <paramref name="directoryPath"/> is contained within <paramref name="rootDirectory"/>
    /// with no reparse-point escape, then ensures the directory exists.
    /// </summary>
    public static void EnsureSafeDirectory(
        string rootDirectory,
        string directoryPath,
        bool allowEqualToRoot = true,
        Func<string, SymlinkProbeResult>? linkProbe = null)
    {
        ValidateNoReparsePointEscape(
            rootDirectory,
            directoryPath,
            allowEqualToRoot: allowEqualToRoot,
            caseSensitive: null,
            linkProbe: linkProbe);

        Directory.CreateDirectory(directoryPath);

        ValidateNoReparsePointEscape(
            rootDirectory,
            directoryPath,
            allowEqualToRoot: allowEqualToRoot,
            caseSensitive: null,
            linkProbe: linkProbe);
    }

    /// <summary>
    /// Validates that a decompression stream remains within configured uncompressed size and
    /// compression-ratio limits (zip-bomb defense). Fails closed on negative sizes, forged declared
    /// lengths, or excessive expansion ratios once <paramref name="minBytesForRatioCheck"/> is reached.
    /// </summary>
    public static bool TryValidateDecompressionBudget(
        long compressedBytes,
        long uncompressedBytesSoFar,
        long maxUncompressedBytes,
        double maxCompressionRatio,
        out SafePathRejectionReason reason,
        out string? error,
        long declaredUncompressedBytes = -1,
        long minBytesForRatioCheck = DefaultMinBytesForRatioCheck)
    {
        reason = SafePathRejectionReason.None;
        error = null;

        if (compressedBytes < 0 || uncompressedBytesSoFar < 0)
        {
            reason = SafePathRejectionReason.SizeBudgetExceeded;
            error = "Archive entry reported negative compressed or uncompressed size.";
            return false;
        }

        if (maxUncompressedBytes > 0 && uncompressedBytesSoFar > maxUncompressedBytes)
        {
            reason = SafePathRejectionReason.SizeBudgetExceeded;
            error = $"Decompressed payload ({uncompressedBytesSoFar} bytes) exceeded maximum allowed size ({maxUncompressedBytes} bytes).";
            return false;
        }

        if (declaredUncompressedBytes >= 0 && uncompressedBytesSoFar > declaredUncompressedBytes)
        {
            reason = SafePathRejectionReason.SizeBudgetExceeded;
            error = $"Decompressed payload ({uncompressedBytesSoFar} bytes) exceeded declared entry size ({declaredUncompressedBytes} bytes).";
            return false;
        }

        if (maxCompressionRatio >= 1.0 && uncompressedBytesSoFar >= Math.Max(0L, minBytesForRatioCheck))
        {
            double ratio = compressedBytes <= 0
                ? double.PositiveInfinity
                : (double)uncompressedBytesSoFar / compressedBytes;
            if (double.IsInfinity(ratio) || ratio > maxCompressionRatio)
            {
                reason = SafePathRejectionReason.CompressionRatioExceeded;
                error = $"Decompression ratio ({ratio:F1}x for {uncompressedBytesSoFar} / {compressedBytes} bytes) exceeded maximum allowed ratio ({maxCompressionRatio:F1}x).";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates decompression size and ratio limits, throwing <see cref="InvalidDataException"/> on violation.
    /// </summary>
    public static void ValidateDecompressionBudget(
        long compressedBytes,
        long uncompressedBytesSoFar,
        long maxUncompressedBytes,
        double maxCompressionRatio,
        long declaredUncompressedBytes = -1,
        long minBytesForRatioCheck = DefaultMinBytesForRatioCheck)
    {
        if (!TryValidateDecompressionBudget(
                compressedBytes,
                uncompressedBytesSoFar,
                maxUncompressedBytes,
                maxCompressionRatio,
                out _,
                out string? error,
                declaredUncompressedBytes,
                minBytesForRatioCheck))
        {
            throw new InvalidDataException(error ?? "Decompression budget exceeded.");
        }
    }

    /// <summary>
    /// Probes a filesystem entry for symbolic links, directory junctions, or opaque reparse points
    /// (<see cref="FileAttributes.ReparsePoint"/>). Fails closed when an entry carries
    /// <see cref="FileAttributes.ReparsePoint"/> without an inspectable <c>LinkTarget</c>.
    /// </summary>
    public static SymlinkProbeResult ProbeFileSystemEntryStrict(string fullPath)
    {
        try
        {
            var fileInfo = new FileInfo(fullPath);
            string? fileLinkTarget = fileInfo.LinkTarget;
            if (fileLinkTarget != null)
            {
                return new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: fileLinkTarget);
            }

            var dirInfo = new DirectoryInfo(fullPath);
            string? dirLinkTarget = dirInfo.LinkTarget;
            if (dirLinkTarget != null)
            {
                return new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: dirLinkTarget);
            }

            bool exists = fileInfo.Exists || dirInfo.Exists;
            if (exists)
            {
                FileAttributes attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return new SymlinkProbeResult(
                        Exists: true,
                        IsLink: true,
                        ResolvedTargetPath: null,
                        ResolutionFailed: true,
                        FailureReason: "Opaque reparse point without resolvable LinkTarget.");
                }
            }

            return new SymlinkProbeResult(Exists: exists, IsLink: false, ResolvedTargetPath: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SymlinkProbeResult(
                Exists: false,
                IsLink: true,
                ResolvedTargetPath: null,
                ResolutionFailed: true,
                FailureReason: ex.Message);
        }
    }

    private static SymlinkProbeResult ProbeFileSystemWithReparsePointCheck(
        string fullPath,
        string fullRoot,
        bool? caseSensitive)
    {
        bool isAtOrInsideRoot = SafePathValidator.IsPathWithinRoot(
            fullRoot,
            fullPath,
            allowEqualToRoot: true,
            caseSensitive: caseSensitive);

        if (isAtOrInsideRoot)
        {
            return ProbeFileSystemEntryStrict(fullPath);
        }

        // Above the extraction root (e.g. OS-managed /var -> /private/var or cloud-backed user profile),
        // resolve explicit LinkTarget entries while allowing host-managed non-link reparse points.
        try
        {
            var fileInfo = new FileInfo(fullPath);
            string? fileLinkTarget = fileInfo.LinkTarget;
            if (fileLinkTarget != null)
            {
                return new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: fileLinkTarget);
            }

            var dirInfo = new DirectoryInfo(fullPath);
            string? dirLinkTarget = dirInfo.LinkTarget;
            if (dirLinkTarget != null)
            {
                return new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: dirLinkTarget);
            }

            bool exists = fileInfo.Exists || dirInfo.Exists;
            return new SymlinkProbeResult(Exists: exists, IsLink: false, ResolvedTargetPath: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SymlinkProbeResult(
                Exists: false,
                IsLink: true,
                ResolvedTargetPath: null,
                ResolutionFailed: true,
                FailureReason: ex.Message);
        }
    }

    private static bool ContainsControlCharacters(ReadOnlySpan<char> value)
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

    private static bool HasUncOrDevicePrefix(ReadOnlySpan<char> path)
    {
        return path.StartsWith(@"\\?\")
            || path.StartsWith(@"\\.\")
            || path.StartsWith("//?/")
            || path.StartsWith("//./")
            || path.StartsWith(@"\\")
            || path.StartsWith("//");
    }

    private static bool HasDriveLetterPrefix(ReadOnlySpan<char> path)
    {
        if (path.Length < 2 || path[1] != ':')
        {
            return false;
        }

        char drive = path[0];
        return (drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z');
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

    private static string FormatRejectionMessage(string? path, SafePathRejectionReason reason)
    {
        return reason switch
        {
            SafePathRejectionReason.Empty => "Relative path cannot be null, empty, or whitespace.",
            SafePathRejectionReason.ControlCharacter => "Path contains NUL or control characters.",
            SafePathRejectionReason.MixedSeparators => $"Path '{path}' contains mixed forward and backslash separators.",
            SafePathRejectionReason.RepeatedSeparator => $"Path '{path}' contains repeated or empty path segments.",
            SafePathRejectionReason.RootedOrDriveQualified => $"Path '{path}' must not be rooted, drive-qualified, or contain colons.",
            SafePathRejectionReason.UncOrDevicePath => $"Path '{path}' cannot use UNC or device path prefixes.",
            SafePathRejectionReason.TraversalSegment => $"Path '{path}' contains disallowed traversal segment.",
            SafePathRejectionReason.InvalidCharacter => $"Path '{path}' contains invalid filename characters.",
            SafePathRejectionReason.TrailingDotOrWhitespace => $"Path '{path}' contains leading/trailing whitespace or trailing period.",
            SafePathRejectionReason.ReservedDeviceName => $"Path '{path}' contains a reserved Windows device name.",
            SafePathRejectionReason.DirectoryEntry => $"Path '{path}' must reference a file, not a directory.",
            SafePathRejectionReason.EscapesRoot => $"Path '{path}' escapes the allowed root directory.",
            SafePathRejectionReason.SymlinkOrReparsePoint => $"Path '{path}' traverses a symbolic link or reparse point.",
            SafePathRejectionReason.SizeBudgetExceeded => "Decompressed entry exceeded allowed size budget.",
            SafePathRejectionReason.CompressionRatioExceeded => "Decompressed entry exceeded allowed compression ratio.",
            _ => $"Path '{path}' is not permitted."
        };
    }
}
