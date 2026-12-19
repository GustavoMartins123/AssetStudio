#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio;

/// <summary>
/// Result of probing a single filesystem path component for symbolic links or reparse points.
/// </summary>
public readonly record struct SymlinkProbeResult(
    bool Exists,
    bool IsLink,
    string? ResolvedTargetPath,
    bool ResolutionFailed = false,
    string? FailureReason = null);

/// <summary>
/// Validates relative and resolved output paths against directory traversal, rooted/UNC/extended
/// path injection, reserved Windows device names, symlink/junction escapes, and cross-platform
/// case-sensitivity collisions.
/// </summary>
public static class SafePathValidator
{
    private const int MaxSymlinkResolutionDepth = 32;

    /// <summary>
    /// Host filesystem path comparison: case-insensitive on Windows, case-sensitive on Linux/Unix.
    /// </summary>
    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Host filesystem path comparer: case-insensitive on Windows, case-sensitive on Linux/Unix.
    /// </summary>
    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// True when the current OS treats distinct filename casings as distinct paths by default.
    /// </summary>
    public static bool IsCaseSensitiveHost => !OperatingSystem.IsWindows();

    /// <summary>
    /// Creates a path reservation set configured for the specified (or host-default) case sensitivity.
    /// </summary>
    public static HashSet<string> CreateReservedPathSet(bool? caseSensitive = null)
    {
        bool sensitive = caseSensitive ?? IsCaseSensitiveHost;
        return new HashSet<string>(sensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if the given path segment matches a reserved Windows DOS device name
    /// (CON, PRN, AUX, NUL, COM1-COM9, LPT1-LPT9, and the superscript-digit forms using U+00B9, U+00B2 and
    /// U+00B3 that Windows also maps to COM/LPT devices), either bare or with any extension/trailing spaces.
    /// </summary>
    public static bool IsWindowsReservedDeviceName(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        int dotIndex = segment.IndexOf('.');
        ReadOnlySpan<char> stem = (dotIndex >= 0 ? segment.AsSpan(0, dotIndex) : segment.AsSpan()).Trim();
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
    /// Validates and normalizes a relative file path into canonical forward-slash form.
    /// Rejects null/empty/whitespace, NUL/control characters, rooted/drive-qualified/UNC/extended
    /// paths, dot/parent traversal segments, empty segments, invalid characters, and Windows
    /// reserved device names.
    /// </summary>
    public static bool TryNormalizeRelativePath(
        string? relativePath,
        out string normalizedPosixPath,
        out string? error)
    {
        normalizedPosixPath = string.Empty;
        error = null;

        if (string.IsNullOrEmpty(relativePath))
        {
            error = "Relative path cannot be null or empty.";
            return false;
        }

        if (ContainsDisallowedControlCharacters(relativePath))
        {
            error = "Relative path contains NUL or control characters.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "Relative path cannot be whitespace.";
            return false;
        }

        if (relativePath != relativePath.Trim())
        {
            error = $"Relative path '{relativePath}' cannot have leading or trailing whitespace.";
            return false;
        }

        if (HasExtendedOrUncPrefix(relativePath))
        {
            error = $"Relative path '{relativePath}' cannot use UNC or extended device prefixes.";
            return false;
        }

        if (relativePath.IndexOf(':') >= 0)
        {
            error = $"Relative path '{relativePath}' cannot contain drive letters or colons.";
            return false;
        }

        if (relativePath.StartsWith('/')
            || relativePath.StartsWith('\\')
            || Path.IsPathRooted(relativePath)
            || Path.IsPathFullyQualified(relativePath))
        {
            error = $"Relative path '{relativePath}' must not be rooted or drive-qualified.";
            return false;
        }

        string candidate = relativePath.Replace('\\', '/');
        if (candidate.EndsWith('/'))
        {
            error = $"Relative path '{relativePath}' must point to a file, not a directory.";
            return false;
        }

        string[] segments = candidate.Split('/');
        if (segments.Length == 0)
        {
            error = "Relative path cannot be empty.";
            return false;
        }

        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0)
            {
                error = $"Relative path '{relativePath}' contains an empty path segment.";
                return false;
            }

            if (seg is "." or "..")
            {
                error = $"Relative path '{relativePath}' contains disallowed traversal segment '{seg}'.";
                return false;
            }

            if (seg != seg.Trim())
            {
                error = $"Relative path '{relativePath}' contains a segment with leading or trailing whitespace.";
                return false;
            }

            if (seg.EndsWith('.'))
            {
                error = $"Relative path '{relativePath}' contains a segment ending with a period.";
                return false;
            }

            foreach (char ch in seg)
            {
                if (ch < 0x20 || ch == 0x7F || ch is '<' or '>' or ':' or '"' or '|' or '?' or '*')
                {
                    error = $"Relative path '{relativePath}' contains invalid character '{ch}'.";
                    return false;
                }
            }

            if (IsWindowsReservedDeviceName(seg))
            {
                error = $"Relative path '{relativePath}' contains reserved Windows device name '{seg}'.";
                return false;
            }
        }

        normalizedPosixPath = string.Join('/', segments);
        return true;
    }

    /// <summary>
    /// Validates and normalizes a relative file path, throwing <see cref="InvalidDataException"/> on violation.
    /// </summary>
    public static string NormalizeRelativePath(string? relativePath)
    {
        if (!TryNormalizeRelativePath(relativePath, out string normalized, out string? error))
        {
            throw new InvalidDataException(error ?? $"Invalid relative path '{relativePath}'.");
        }

        return normalized;
    }

    /// <summary>
    /// Checks whether <paramref name="candidatePath"/> is canonically contained within <paramref name="rootDirectory"/>
    /// using OS-aware (or explicitly specified) case sensitivity and sibling-prefix protection.
    /// </summary>
    public static bool IsPathWithinRoot(
        string rootDirectory,
        string candidatePath,
        bool allowEqualToRoot = false,
        bool? caseSensitive = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory)
            || string.IsNullOrWhiteSpace(candidatePath)
            || ContainsDisallowedControlCharacters(rootDirectory)
            || ContainsDisallowedControlCharacters(candidatePath))
        {
            return false;
        }

        string fullRoot;
        string fullCandidate;
        try
        {
            fullRoot = NormalizeFullPath(rootDirectory);
            fullCandidate = NormalizeFullPath(candidatePath);
        }
        catch
        {
            return false;
        }

        return IsNormalizedPathWithinRoot(fullRoot, fullCandidate, allowEqualToRoot, caseSensitive);
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> beneath <paramref name="rootDirectory"/>, verifying
    /// path normalization, canonical containment, and (by default) absence of symlink/junction escapes.
    /// </summary>
    public static bool TryResolveSafeOutputPath(
        string rootDirectory,
        string? relativePath,
        out string resolvedFullPath,
        out string? error,
        bool validateNoSymlinkEscape = true,
        bool? caseSensitive = null)
    {
        resolvedFullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rootDirectory) || ContainsDisallowedControlCharacters(rootDirectory))
        {
            error = "Root directory is required and cannot contain control characters.";
            return false;
        }

        if (!TryNormalizeRelativePath(relativePath, out string normalizedPosix, out error))
        {
            return false;
        }

        string fullRoot;
        string candidate;
        try
        {
            fullRoot = NormalizeFullPath(rootDirectory);
            string relativeNative = normalizedPosix.Replace('/', Path.DirectorySeparatorChar);
            candidate = NormalizeFullPath(Path.Combine(fullRoot, relativeNative));
        }
        catch (Exception ex)
        {
            error = $"Failed to resolve output path '{relativePath}': {ex.Message}";
            return false;
        }

        if (!IsNormalizedPathWithinRoot(fullRoot, candidate, allowEqualToRoot: false, caseSensitive: caseSensitive))
        {
            error = $"Relative path '{relativePath}' escapes root directory '{fullRoot}'.";
            return false;
        }

        if (validateNoSymlinkEscape
            && !TryValidateTargetWithinRoot(
                fullRoot,
                candidate,
                out error,
                linkProbe: null,
                allowEqualToRoot: false,
                caseSensitive: caseSensitive))
        {
            return false;
        }

        resolvedFullPath = candidate;
        return true;
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> beneath <paramref name="rootDirectory"/>, throwing
    /// <see cref="ArgumentException"/> for an invalid root or <see cref="InvalidDataException"/> for any unsafe path.
    /// </summary>
    public static string ResolveSafeOutputPath(
        string rootDirectory,
        string? relativePath,
        bool validateNoSymlinkEscape = true,
        bool? caseSensitive = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || ContainsDisallowedControlCharacters(rootDirectory))
        {
            throw new ArgumentException("Root directory is required and cannot contain control characters.", nameof(rootDirectory));
        }

        if (!TryResolveSafeOutputPath(
                rootDirectory,
                relativePath,
                out string resolvedFullPath,
                out string? error,
                validateNoSymlinkEscape,
                caseSensitive))
        {
            throw new InvalidDataException(error ?? $"Unsafe output path '{relativePath}'.");
        }

        return resolvedFullPath;
    }

    /// <summary>
    /// Walks every path component from <paramref name="rootDirectory"/> down to <paramref name="targetPath"/>
    /// and verifies that neither lexical traversal nor any symbolic link / junction / reparse point can
    /// redirect access outside <paramref name="rootDirectory"/>.
    /// </summary>
    public static bool TryValidateNoSymlinkEscape(
        string rootDirectory,
        string targetPath,
        out string? error,
        bool allowEqualToRoot = false)
    {
        return TryValidateTargetWithinRoot(
            rootDirectory,
            targetPath,
            out error,
            linkProbe: null,
            allowEqualToRoot: allowEqualToRoot,
            caseSensitive: null);
    }

    /// <summary>
    /// Walks every path component from <paramref name="rootDirectory"/> down to <paramref name="targetPath"/>
    /// and throws <see cref="InvalidDataException"/> if any traversal or symlink/junction escape is detected.
    /// </summary>
    public static void ValidateNoSymlinkEscape(
        string rootDirectory,
        string targetPath,
        bool allowEqualToRoot = false)
    {
        ValidateTargetWithinRoot(
            rootDirectory,
            targetPath,
            linkProbe: null,
            allowEqualToRoot: allowEqualToRoot,
            caseSensitive: null);
    }

    /// <summary>
    /// Validates lexical and link-resolved containment of <paramref name="targetPath"/> within
    /// <paramref name="rootDirectory"/> using full component-by-component POSIX path-lookup expansion,
    /// accepting an optional custom link probe for deterministic testing.
    /// </summary>
    public static bool TryValidateTargetWithinRoot(
        string rootDirectory,
        string targetPath,
        out string? error,
        Func<string, SymlinkProbeResult>? linkProbe = null,
        bool allowEqualToRoot = false,
        bool? caseSensitive = null)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(rootDirectory) || ContainsDisallowedControlCharacters(rootDirectory))
        {
            error = "Root directory is required and cannot contain control characters.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(targetPath) || ContainsDisallowedControlCharacters(targetPath))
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

        if (!IsNormalizedPathWithinRoot(fullRoot, fullTarget, allowEqualToRoot, caseSensitive))
        {
            error = $"Target path '{targetPath}' escapes root directory '{fullRoot}'.";
            return false;
        }

        Func<string, SymlinkProbeResult> rootProbe = linkProbe ?? (path => ProbeFileSystemEntry(path, failClosedOnOpaqueReparsePoint: false));
        Func<string, SymlinkProbeResult> probe = linkProbe ?? (path => ProbeFileSystemEntry(path, failClosedOnOpaqueReparsePoint: true));
        StringComparison comparison = GetComparison(caseSensitive);

        if (!TryResolveCanonicalRoot(fullRoot, rootProbe, out string canonicalRoot, out error))
        {
            return false;
        }

        if (string.Equals(fullTarget, fullRoot, comparison))
        {
            return allowEqualToRoot;
        }

        string rootPrefix = EnsureTrailingDirectorySeparator(fullRoot);
        string relativePart = fullTarget.Substring(rootPrefix.Length);
        var pending = new LinkedList<string>();
        AppendPathSegments(pending, relativePart);

        string current = canonicalRoot;
        int remainingHops = MaxSymlinkResolutionDepth;

        while (pending.Count > 0)
        {
            string segment = pending.First!.Value;
            pending.RemoveFirst();

            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (string.Equals(current, canonicalRoot, comparison))
                {
                    error = $"Blocked symbolic link traversal above root directory '{canonicalRoot}'.";
                    return false;
                }

                string? parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent))
                {
                    error = $"Blocked symbolic link traversal above root directory '{canonicalRoot}'.";
                    return false;
                }

                string normalizedParent = NormalizeFullPath(parent);
                if (!IsNormalizedPathWithinRoot(canonicalRoot, normalizedParent, allowEqualToRoot: true, caseSensitive))
                {
                    error = $"Blocked symbolic link traversal to '{normalizedParent}' outside root directory '{canonicalRoot}'.";
                    return false;
                }

                current = normalizedParent;
                continue;
            }

            string candidate;
            try
            {
                candidate = NormalizeFullPath(Path.Combine(current, segment));
            }
            catch (Exception ex)
            {
                error = $"Failed to combine path segment '{segment}': {ex.Message}";
                return false;
            }

            if (!IsNormalizedPathWithinRoot(canonicalRoot, candidate, allowEqualToRoot: false, caseSensitive))
            {
                error = $"Target path '{targetPath}' escapes root directory '{canonicalRoot}'.";
                return false;
            }

            SymlinkProbeResult result = probe(candidate);
            if (result.ResolutionFailed)
            {
                error = $"Blocked unresolvable symbolic link at '{candidate}': {result.FailureReason ?? "resolution failed"}";
                return false;
            }

            if (!result.IsLink)
            {
                current = candidate;
                continue;
            }

            if (remainingHops-- <= 0)
            {
                error = $"Blocked symbolic link loop or excessive link depth at '{candidate}'.";
                return false;
            }

            string? rawTarget = result.ResolvedTargetPath;
            if (string.IsNullOrWhiteSpace(rawTarget) || ContainsDisallowedControlCharacters(rawTarget))
            {
                error = $"Blocked symbolic link with unresolvable target at '{candidate}'.";
                return false;
            }

            if (!TryExpandLinkTargetWithinRoot(
                    candidate,
                    rawTarget,
                    fullRoot,
                    canonicalRoot,
                    comparison,
                    pending,
                    ref current,
                    out error))
            {
                return false;
            }
        }

        if (!IsNormalizedPathWithinRoot(canonicalRoot, current, allowEqualToRoot, caseSensitive))
        {
            error = $"Resolved path '{current}' escapes root directory '{canonicalRoot}'.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates lexical and link-resolved containment of <paramref name="targetPath"/> within
    /// <paramref name="rootDirectory"/>, throwing <see cref="InvalidDataException"/> on violation.
    /// </summary>
    public static void ValidateTargetWithinRoot(
        string rootDirectory,
        string targetPath,
        Func<string, SymlinkProbeResult>? linkProbe = null,
        bool allowEqualToRoot = false,
        bool? caseSensitive = null)
    {
        if (!TryValidateTargetWithinRoot(
                rootDirectory,
                targetPath,
                out string? error,
                linkProbe,
                allowEqualToRoot,
                caseSensitive))
        {
            throw new InvalidDataException(error ?? $"Target path '{targetPath}' escapes root directory '{rootDirectory}'.");
        }
    }

    /// <summary>
    /// Validates a standalone writable output file path when no extraction root was supplied by the caller.
    /// Rejects null/empty/control characters, reserved Windows device names in the file name, and existing
    /// symbolic links at the destination file path.
    /// </summary>
    public static void ValidateWritableOutputFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Output file path is required.", nameof(filePath));
        }

        if (ContainsDisallowedControlCharacters(filePath))
        {
            throw new InvalidDataException("Output file path contains NUL or control characters.");
        }

        string fullPath;
        try
        {
            fullPath = NormalizeFullPath(filePath);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Invalid output file path '{filePath}': {ex.Message}", ex);
        }

        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new InvalidDataException($"Output file path '{filePath}' does not specify a file name.");
        }

        if (IsWindowsReservedDeviceName(fileName))
        {
            throw new InvalidDataException($"Output file path '{filePath}' targets reserved Windows device name '{fileName}'.");
        }

        SymlinkProbeResult probe = ProbeFileSystemEntry(fullPath, failClosedOnOpaqueReparsePoint: true);
        if (probe.ResolutionFailed || probe.IsLink)
        {
            throw new InvalidDataException($"Refusing to write through symbolic link destination '{fullPath}'.");
        }
    }

    /// <summary>
    /// Reserves a unique, safe output path under <paramref name="rootDirectory"/>.
    /// Preserves distinct-case relative paths when case-sensitive, and applies deterministic
    /// numeric suffixes (<c>_2</c>, <c>_3</c>, ...) on case-insensitive collisions.
    /// </summary>
    public static string ReserveUniqueSafeOutputPath(
        string rootDirectory,
        string relativePath,
        ISet<string> reservedPaths,
        bool checkExistingOnDisk = false,
        bool? caseSensitive = null)
    {
        ArgumentNullException.ThrowIfNull(reservedPaths);

        string resolvedBase = ResolveSafeOutputPath(
            rootDirectory,
            relativePath,
            validateNoSymlinkEscape: true,
            caseSensitive: caseSensitive);

        StringComparison comparison = GetComparison(caseSensitive);
        if (!ContainsReservedPath(reservedPaths, resolvedBase, comparison)
            && (!checkExistingOnDisk || !PathEntryExistsOrIsLink(resolvedBase)))
        {
            reservedPaths.Add(resolvedBase);
            return resolvedBase;
        }

        string normalizedPosix = NormalizeRelativePath(relativePath);
        int lastSlash = normalizedPosix.LastIndexOf('/');
        string dirPart = lastSlash >= 0 ? normalizedPosix.Substring(0, lastSlash + 1) : string.Empty;
        string fileName = lastSlash >= 0 ? normalizedPosix.Substring(lastSlash + 1) : normalizedPosix;

        string ext = Path.GetExtension(fileName);
        string stem = ext.Length > 0 && fileName.Length > ext.Length
            ? fileName.Substring(0, fileName.Length - ext.Length)
            : fileName;

        for (int suffix = 2; suffix < int.MaxValue; suffix++)
        {
            string candidateRel = $"{dirPart}{stem}_{suffix}{ext}";
            string candidateFull = ResolveSafeOutputPath(
                rootDirectory,
                candidateRel,
                validateNoSymlinkEscape: true,
                caseSensitive: caseSensitive);

            if (!ContainsReservedPath(reservedPaths, candidateFull, comparison)
                && (!checkExistingOnDisk || !PathEntryExistsOrIsLink(candidateFull)))
            {
                reservedPaths.Add(candidateFull);
                return candidateFull;
            }
        }

        throw new IOException($"Could not allocate a unique output path for '{relativePath}'.");
    }

    private static bool TryExpandLinkTargetWithinRoot(
        string linkPath,
        string rawTarget,
        string fullRoot,
        string canonicalRoot,
        StringComparison comparison,
        LinkedList<string> pending,
        ref string current,
        out string? error)
    {
        error = null;

        if (HasExtendedOrUncPrefix(rawTarget) && !HasExtendedOrUncPrefix(canonicalRoot))
        {
            error = $"Blocked symbolic link escape: '{linkPath}' targets UNC or device path '{rawTarget}'.";
            return false;
        }

        bool isRooted = Path.IsPathRooted(rawTarget)
            || rawTarget.StartsWith('/')
            || rawTarget.StartsWith('\\');

        if (!isRooted)
        {
            // Reject Windows drive-relative paths like "C:foo" that are not fully qualified.
            if (OperatingSystem.IsWindows() && rawTarget.IndexOf(':') >= 0)
            {
                error = $"Blocked symbolic link escape: '{linkPath}' targets drive-qualified path '{rawTarget}'.";
                return false;
            }

            // Relative symlink target: keep current = link parent (already symlink-free and inside canonicalRoot)
            // and prepend every segment so intermediate symlinks and '..' are expanded in strict POSIX order.
            PrependPathSegments(pending, rawTarget);
            return true;
        }

        // Reject rooted-without-drive paths on Windows (e.g. "\Windows\System32") that are not fully qualified.
        if (OperatingSystem.IsWindows() && !Path.IsPathFullyQualified(rawTarget))
        {
            error = $"Blocked symbolic link escape: '{linkPath}' targets unqualified rooted path '{rawTarget}'.";
            return false;
        }

        // Absolute symlink target: preserve raw segments without collapsing '..' before symlink expansion,
        // verify it starts under canonicalRoot (or fullRoot when root itself traversed a host symlink),
        // then reset current = canonicalRoot and prepend all target segments so every intermediate segment is probed.
        string normalizedSeparators = NormalizeSeparatorsPreservingDotSegments(rawTarget);
        if (TryStripRootPrefix(normalizedSeparators, canonicalRoot, comparison, out string remainder))
        {
            current = canonicalRoot;
            PrependPathSegments(pending, remainder);
            return true;
        }

        if (!string.Equals(fullRoot, canonicalRoot, comparison)
            && TryStripRootPrefix(normalizedSeparators, fullRoot, comparison, out remainder))
        {
            current = canonicalRoot;
            PrependPathSegments(pending, remainder);
            return true;
        }

        error = $"Blocked symbolic link escape: '{linkPath}' resolves to '{rawTarget}' outside root '{canonicalRoot}'.";
        return false;
    }

    private static bool TryResolveCanonicalRoot(
        string fullRoot,
        Func<string, SymlinkProbeResult> probe,
        out string canonicalRoot,
        out string? error)
    {
        canonicalRoot = fullRoot;
        error = null;

        string? pathRoot = Path.GetPathRoot(fullRoot);
        if (string.IsNullOrEmpty(pathRoot))
        {
            return true;
        }

        string current = NormalizeFullPath(pathRoot);
        string prefix = EnsureTrailingDirectorySeparator(current);
        if (fullRoot.Length <= prefix.Length)
        {
            return true;
        }

        var pending = new LinkedList<string>();
        AppendPathSegments(pending, fullRoot.Substring(prefix.Length));

        int remainingHops = MaxSymlinkResolutionDepth;
        while (pending.Count > 0)
        {
            string segment = pending.First!.Value;
            pending.RemoveFirst();

            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                string? parent = Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(parent))
                {
                    current = NormalizeFullPath(parent);
                }
                continue;
            }

            string stepPath;
            try
            {
                stepPath = NormalizeFullPath(Path.Combine(current, segment));
            }
            catch (Exception ex)
            {
                error = $"Failed to resolve root directory component '{segment}': {ex.Message}";
                return false;
            }

            SymlinkProbeResult result = probe(stepPath);
            if (result.ResolutionFailed)
            {
                error = $"Failed to resolve root directory component '{stepPath}': {result.FailureReason ?? "resolution failed"}";
                return false;
            }

            if (!result.IsLink)
            {
                current = stepPath;
                continue;
            }

            if (remainingHops-- <= 0)
            {
                error = $"Root directory '{fullRoot}' exceeded maximum symlink resolution depth.";
                return false;
            }

            string? rawTarget = result.ResolvedTargetPath;
            if (string.IsNullOrWhiteSpace(rawTarget) || ContainsDisallowedControlCharacters(rawTarget))
            {
                error = $"Root directory link component '{stepPath}' could not be resolved.";
                return false;
            }

            bool isRooted = Path.IsPathRooted(rawTarget)
                || rawTarget.StartsWith('/')
                || rawTarget.StartsWith('\\');

            if (!isRooted)
            {
                PrependPathSegments(pending, rawTarget);
                continue;
            }

            string? targetRoot = Path.GetPathRoot(rawTarget);
            if (string.IsNullOrEmpty(targetRoot))
            {
                error = $"Root directory link component '{stepPath}' resolved to invalid target '{rawTarget}'.";
                return false;
            }

            string normalizedTarget = NormalizeSeparatorsPreservingDotSegments(rawTarget);
            string normalizedTargetRoot = NormalizeFullPath(targetRoot);
            string targetRootPrefix = EnsureTrailingDirectorySeparator(normalizedTargetRoot);
            string remainder = normalizedTarget.Length > targetRootPrefix.Length
                ? normalizedTarget.Substring(targetRootPrefix.Length)
                : string.Empty;

            current = normalizedTargetRoot;
            PrependPathSegments(pending, remainder);
        }

        canonicalRoot = current;
        return true;
    }

    private static SymlinkProbeResult ProbeFileSystemEntry(string fullPath, bool failClosedOnOpaqueReparsePoint = false)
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
            if (exists && failClosedOnOpaqueReparsePoint)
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

    private static void AppendPathSegments(LinkedList<string> list, string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return;
        }

        string[] parts = relativePath.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            list.AddLast(parts[i]);
        }
    }

    private static void PrependPathSegments(LinkedList<string> list, string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        string[] parts = path.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            list.AddFirst(parts[i]);
        }
    }

    private static string NormalizeSeparatorsPreservingDotSegments(string path)
    {
        char sep = Path.DirectorySeparatorChar;
        string replaced = path.Replace(Path.AltDirectorySeparatorChar, sep);
        if (replaced.Length <= 1)
        {
            return replaced;
        }

        // Preserve leading "\\" UNC prefix on Windows while collapsing redundant internal separators.
        int start = 0;
        var sb = new System.Text.StringBuilder(replaced.Length);
        if (OperatingSystem.IsWindows() && replaced.StartsWith(@"\\", StringComparison.Ordinal))
        {
            sb.Append(@"\\");
            start = 2;
        }

        bool lastWasSep = false;
        for (int i = start; i < replaced.Length; i++)
        {
            char ch = replaced[i];
            if (ch == sep)
            {
                if (!lastWasSep)
                {
                    sb.Append(sep);
                    lastWasSep = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastWasSep = false;
            }
        }

        string result = sb.ToString();
        string? root = Path.GetPathRoot(result);
        if (!string.IsNullOrEmpty(root) && string.Equals(result, root, PathComparison))
        {
            return result;
        }

        return result.TrimEnd(sep);
    }

    private static bool TryStripRootPrefix(
        string normalizedPath,
        string normalizedRoot,
        StringComparison comparison,
        out string remainder)
    {
        remainder = string.Empty;
        if (string.Equals(normalizedPath, normalizedRoot, comparison))
        {
            return true;
        }

        string rootWithSep = EnsureTrailingDirectorySeparator(normalizedRoot);
        if (normalizedPath.StartsWith(rootWithSep, comparison))
        {
            remainder = normalizedPath.Substring(rootWithSep.Length);
            return true;
        }

        return false;
    }

    private static bool PathEntryExistsOrIsLink(string fullPath)
    {
        SymlinkProbeResult probe = ProbeFileSystemEntry(fullPath);
        return probe.Exists || probe.IsLink || probe.ResolutionFailed;
    }

    private static bool ContainsReservedPath(ISet<string> reservedPaths, string candidate, StringComparison comparison)
    {
        if (reservedPaths is HashSet<string> hs)
        {
            if ((comparison == StringComparison.Ordinal && ReferenceEquals(hs.Comparer, StringComparer.Ordinal))
                || (comparison == StringComparison.OrdinalIgnoreCase && ReferenceEquals(hs.Comparer, StringComparer.OrdinalIgnoreCase)))
            {
                return hs.Contains(candidate);
            }
        }

        foreach (string existing in reservedPaths)
        {
            if (string.Equals(existing, candidate, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNormalizedPathWithinRoot(
        string fullRoot,
        string fullCandidate,
        bool allowEqualToRoot,
        bool? caseSensitive)
    {
        StringComparison comparison = GetComparison(caseSensitive);
        if (string.Equals(fullCandidate, fullRoot, comparison))
        {
            return allowEqualToRoot;
        }

        string rootWithSep = EnsureTrailingDirectorySeparator(fullRoot);
        return fullCandidate.StartsWith(rootWithSep, comparison);
    }

    private static StringComparison GetComparison(bool? caseSensitive)
    {
        bool sensitive = caseSensitive ?? IsCaseSensitiveHost;
        return sensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    private static string NormalizeFullPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, PathComparison))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string EnsureTrailingDirectorySeparator(string normalizedPath)
    {
        return normalizedPath.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedPath
            : normalizedPath + Path.DirectorySeparatorChar;
    }

    private static bool ContainsDisallowedControlCharacters(string value)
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

    private static bool HasExtendedOrUncPrefix(string path)
    {
        return path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal)
            || path.StartsWith("//?/", StringComparison.Ordinal)
            || path.StartsWith("//./", StringComparison.Ordinal)
            || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal);
    }
}
