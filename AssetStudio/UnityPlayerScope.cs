using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio;

/// <summary>Identifies the Unity player that owns a physical file, including bundled entries.</summary>
public static class UnityPlayerScope
{
    private static StringComparison Comparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsSeparator(char c) => c is '/' or '\\';

    private static bool IsUnityPlayerLayoutChild(ReadOnlySpan<char> part) =>
        part.Equals("Managed", StringComparison.OrdinalIgnoreCase)
        || part.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase)
        || part.Equals("Resources", StringComparison.OrdinalIgnoreCase)
        || part.Equals("il2cpp_data", StringComparison.OrdinalIgnoreCase)
        || part.Equals("Plugins", StringComparison.OrdinalIgnoreCase)
        || part.Equals("UnitySubsystems", StringComparison.OrdinalIgnoreCase)
        || part.Equals("aa", StringComparison.OrdinalIgnoreCase);

    private static bool EndsWithParentPair(ReadOnlySpan<char> parent, string first, string second)
    {
        int end = parent.Length;
        while (end > 0 && IsSeparator(parent[end - 1]))
            end--;
        if (end == 0)
            return false;

        int secondStart = parent[..end].LastIndexOfAny('/', '\\') + 1;
        if (!parent[secondStart..end].Equals(second, StringComparison.OrdinalIgnoreCase) || secondStart <= 1)
            return false;

        int firstEnd = secondStart - 1;
        while (firstEnd > 0 && IsSeparator(parent[firstEnd - 1]))
            firstEnd--;
        if (firstEnd == 0)
            return false;

        int firstStart = parent[..firstEnd].LastIndexOfAny('/', '\\') + 1;
        return parent[firstStart..firstEnd].Equals(first, StringComparison.OrdinalIgnoreCase);
    }

    private static bool NeedsNormalization(ReadOnlySpan<char> path)
    {
        int i = 0;
        bool isWindowsUnc = OperatingSystem.IsWindows()
            && path.Length >= 2
            && IsSeparator(path[0])
            && IsSeparator(path[1])
            && (path.Length == 2 || !IsSeparator(path[2]));
        if (isWindowsUnc)
            i = 2;

        bool prevSep = false;
        while (i < path.Length)
        {
            char c = path[i];
            if (IsSeparator(c))
            {
                if (prevSep && i != 0)
                    return true;
                prevSep = true;
                i++;
                continue;
            }

            if (c == '.' && (i == 0 || prevSep))
            {
                int segEnd = i + 1;
                if (segEnd == path.Length || IsSeparator(path[segEnd]))
                    return true;
                if (path[segEnd] == '.' && (segEnd + 1 == path.Length || IsSeparator(path[segEnd + 1])))
                    return true;
            }

            prevSep = false;
            i++;
        }

        return false;
    }

    private static ReadOnlySpan<char> TrimTrailingSeparators(ReadOnlySpan<char> path)
    {
        int end = path.Length;
        while (end > 0 && IsSeparator(path[end - 1]))
            end--;
        return path[..end];
    }

    private static string NormalizePath(ReadOnlySpan<char> path)
    {
        if (path.IsEmpty)
            return string.Empty;

        string prefix = string.Empty;
        int start = 0;
        bool isRooted = false;

        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            if (path.Length >= 3 && IsSeparator(path[2]))
            {
                prefix = string.Concat(path[..2], "/");
                start = 3;
                isRooted = true;
            }
            else
            {
                prefix = path[..2].ToString();
                start = 2;
            }
        }
        else if (OperatingSystem.IsWindows()
            && path.Length >= 2
            && IsSeparator(path[0])
            && IsSeparator(path[1])
            && (path.Length == 2 || !IsSeparator(path[2])))
        {
            int pos = 2;
            while (pos < path.Length && !IsSeparator(path[pos]))
                pos++;
            int serverEnd = pos;
            while (pos < path.Length && IsSeparator(path[pos]))
                pos++;
            int shareStart = pos;
            while (pos < path.Length && !IsSeparator(path[pos]))
                pos++;
            if (shareStart < pos)
            {
                prefix = string.Concat("//", path[2..serverEnd], "/", path[shareStart..pos]);
                start = pos;
                isRooted = true;
            }
            else
            {
                prefix = "//";
                start = pos;
                isRooted = true;
            }
        }
        else if (IsSeparator(path[0]))
        {
            prefix = "/";
            start = 1;
            isRooted = true;
        }

        var segments = new List<string>();
        int i = start;
        while (i < path.Length)
        {
            while (i < path.Length && IsSeparator(path[i]))
                i++;
            if (i >= path.Length)
                break;
            int segStart = i;
            while (i < path.Length && !IsSeparator(path[i]))
                i++;
            var seg = path[segStart..i];
            if (seg.Length == 1 && seg[0] == '.')
                continue;
            if (seg.Length == 2 && seg[0] == '.' && seg[1] == '.')
            {
                if (segments.Count > 0 && segments[^1] != "..")
                    segments.RemoveAt(segments.Count - 1);
                else if (!isRooted)
                    segments.Add("..");
                continue;
            }
            segments.Add(seg.ToString());
        }

        if (segments.Count == 0)
            return prefix;
        if (prefix.Length == 0)
            return string.Join('/', segments);
        return prefix.EndsWith('/')
            ? string.Concat(prefix, string.Join('/', segments))
            : string.Concat(prefix, "/", string.Join('/', segments));
    }

    private static ReadOnlySpan<char> GetNormalizedSpan(string? path, out string? ownedNormalized)
    {
        if (string.IsNullOrEmpty(path))
        {
            ownedNormalized = null;
            return default;
        }

        ReadOnlySpan<char> span = path.AsSpan();
        if (!NeedsNormalization(span))
        {
            ownedNormalized = null;
            return TrimTrailingSeparators(span);
        }

        ownedNormalized = NormalizePath(span);
        return TrimTrailingSeparators(ownedNormalized.AsSpan());
    }

    private static ReadOnlySpan<char> DataDirectory(ReadOnlySpan<char> path)
    {
        path = TrimTrailingSeparators(path);
        int end = path.Length;
        ReadOnlySpan<char> nextPart = default;
        bool hasNext = false;
        bool hasGrandchild = false;

        while (end > 0)
        {
            int start = path[..end].LastIndexOfAny('/', '\\') + 1;
            var part = path[start..end];
            if (part.Length > "_Data".Length
                && part.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
                && !part.Equals("il2cpp_data", StringComparison.OrdinalIgnoreCase))
                return path[..end];
            if (part.Equals("Data", StringComparison.OrdinalIgnoreCase))
            {
                if (start > 0)
                {
                    var parent = path[..(start - 1)];
                    if (EndsWithParentPair(parent, "assets", "bin")
                        || EndsWithParentPair(parent, "Contents", "Resources"))
                        return path[..end];
                }

                if (!hasNext || !hasGrandchild || IsUnityPlayerLayoutChild(nextPart))
                    return path[..end];
            }

            if (hasNext)
                hasGrandchild = true;
            else
                hasNext = true;
            nextPart = part;
            end = start - 1;
        }
        return default;
    }

    private static bool PathsEqualIgnoringSeparatorKind(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (left.Length != right.Length) return false;
        if (left.Equals(right, Comparison)) return true;
        while (!left.IsEmpty)
        {
            int slash = left.IndexOfAny('/', '\\');
            if (slash < 0) return left.Equals(right, Comparison);
            if (right[slash] is not ('/' or '\\') || !left[..slash].Equals(right[..slash], Comparison))
                return false;
            left = left[(slash + 1)..];
            right = right[(slash + 1)..];
        }
        return true;
    }

    private static bool IsPartiallyRooted(string path) =>
        Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path);

    private static bool IsDotRelative(string path) =>
        (path.Length == 1 && path[0] == '.')
        || (path.Length >= 2 && path[0] == '.' && IsSeparator(path[1]))
        || (path.Length == 2 && path[0] == '.' && path[1] == '.')
        || (path.Length >= 3 && path[0] == '.' && path[1] == '.' && IsSeparator(path[2]));

    private static bool StartsWithParentSegment(ReadOnlySpan<char> path) =>
        path.Length >= 2
        && path[0] == '.'
        && path[1] == '.'
        && (path.Length == 2 || IsSeparator(path[2]));

    public static bool HasPlayer(string? path)
    {
        var span = GetNormalizedSpan(path, out _);
        return !DataDirectory(span).IsEmpty;
    }

    public static string? GetDataDirectory(string? path)
    {
        var span = GetNormalizedSpan(path, out _);
        var directory = DataDirectory(span);
        return directory.IsEmpty ? null : directory.ToString().Replace('\\', '/');
    }

    public static bool IsSamePlayer(string? sourcePath, string? candidatePath)
    {
        if (ReferenceEquals(sourcePath, candidatePath)) return true;
        var sourceSpan = GetNormalizedSpan(sourcePath, out _);
        var candidateSpan = GetNormalizedSpan(candidatePath, out _);
        var source = DataDirectory(sourceSpan);
        var candidate = DataDirectory(candidateSpan);
        return PathsEqualIgnoringSeparatorKind(source, candidate);
    }

    /// <summary>Compare known origins only. A serialized path never authorizes opening a new file.</summary>
    public static bool MatchesReference(string? sourcePath, string? externalPath, string? candidatePath)
    {
        if (string.IsNullOrEmpty(externalPath) || externalPath.AsSpan().IndexOfAny('/', '\\') < 0
            || externalPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
            || externalPath.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase))
            return IsSamePlayer(sourcePath, candidatePath);

        if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(candidatePath)) return false;

        bool sourceFullyQualified = Path.IsPathFullyQualified(sourcePath);
        bool candidateFullyQualified = Path.IsPathFullyQualified(candidatePath);
        bool externalFullyQualified = Path.IsPathFullyQualified(externalPath);

        if (!IsPartiallyRooted(sourcePath) && !IsPartiallyRooted(candidatePath) && !IsPartiallyRooted(externalPath))
        {
            if (externalFullyQualified && candidateFullyQualified)
            {
                var extSpan = GetNormalizedSpan(externalPath, out _);
                var candSpan = GetNormalizedSpan(candidatePath, out _);
                return PathsEqualIgnoringSeparatorKind(extSpan, candSpan);
            }

            if (!externalFullyQualified && sourceFullyQualified == candidateFullyQualified)
            {
                var srcSpan = GetNormalizedSpan(sourcePath, out _);
                int lastSlash = srcSpan.LastIndexOfAny('/', '\\');
                if (lastSlash < 0)
                    return false;

                var srcDir = lastSlash == 0 ? srcSpan[..1] : srcSpan[..lastSlash];
                string combined = srcDir.Length == 1 && IsSeparator(srcDir[0])
                    ? string.Concat(srcDir, externalPath)
                    : string.Concat(srcDir, "/", externalPath);
                var targetSpan = GetNormalizedSpan(combined, out _);
                var candSpan = GetNormalizedSpan(candidatePath, out _);
                if (PathsEqualIgnoringSeparatorKind(targetSpan, candSpan))
                    return true;

                if (!IsDotRelative(externalPath)
                    && DataDirectory(srcSpan).IsEmpty
                    && DataDirectory(candSpan).IsEmpty)
                {
                    var extSpan = GetNormalizedSpan(externalPath, out _);
                    if (!extSpan.IsEmpty
                        && !StartsWithParentSegment(extSpan)
                        && candSpan.Length > extSpan.Length
                        && IsSeparator(candSpan[candSpan.Length - extSpan.Length - 1])
                        && PathsEqualIgnoringSeparatorKind(candSpan[^extSpan.Length..], extSpan))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        try
        {
            string name = externalPath.Replace('\\', Path.DirectorySeparatorChar);
            string? directory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(directory)) return false;
            string target = Path.GetFullPath(name, Path.GetFullPath(directory));
            return string.Equals(target, Path.GetFullPath(candidatePath), Comparison);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
