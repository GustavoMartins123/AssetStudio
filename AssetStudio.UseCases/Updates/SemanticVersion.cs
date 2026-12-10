#nullable enable
using System;
using System.Globalization;

namespace AssetStudio.Updates;

/// <summary>
/// Semantic Version 2.0 parser and comparator supporting optional leading <c>v</c> prefix,
/// 3- or 4-segment numeric cores, pre-release identifiers (e.g. <c>0.25.0-rc.1</c>),
/// and build metadata (ignored for precedence).
/// </summary>
public sealed class SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    public SemanticVersion(int major, int minor, int patch, int revision = 0, string? prerelease = null, string? buildMetadata = null)
    {
        if (major < 0) throw new ArgumentOutOfRangeException(nameof(major));
        if (minor < 0) throw new ArgumentOutOfRangeException(nameof(minor));
        if (patch < 0) throw new ArgumentOutOfRangeException(nameof(patch));
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));

        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        Prerelease = string.IsNullOrWhiteSpace(prerelease) ? string.Empty : prerelease.Trim();
        BuildMetadata = string.IsNullOrWhiteSpace(buildMetadata) ? string.Empty : buildMetadata.Trim();
    }

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public int Revision { get; }
    public string Prerelease { get; }
    public string BuildMetadata { get; }

    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public string NormalizedString
    {
        get
        {
            var core = Revision > 0
                ? $"{Major}.{Minor}.{Patch}.{Revision}"
                : $"{Major}.{Minor}.{Patch}";
            return IsPrerelease ? $"{core}-{Prerelease}" : core;
        }
    }

    public string PrefixedString => $"v{NormalizedString}";

    public static SemanticVersion Parse(string value)
    {
        if (!TryParse(value, out var parsed) || parsed == null)
        {
            throw new FormatException($"Invalid semantic version string: '{value}'.");
        }

        return parsed;
    }

    public static bool TryParse(string? value, out SemanticVersion? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var span = value.Trim();
        if (span.Length > 1 && (span[0] == 'v' || span[0] == 'V') && char.IsDigit(span[1]))
        {
            span = span[1..].TrimStart();
        }

        string? buildMetadata = null;
        var plusIdx = span.IndexOf('+');
        if (plusIdx >= 0)
        {
            buildMetadata = span[(plusIdx + 1)..];
            span = span[..plusIdx];
        }

        string? prerelease = null;
        var dashIdx = span.IndexOf('-');
        if (dashIdx >= 0)
        {
            prerelease = span[(dashIdx + 1)..];
            if (string.IsNullOrWhiteSpace(prerelease))
            {
                return false;
            }
            span = span[..dashIdx];
        }

        var parts = span.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        var patch = 0;
        var revision = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
        {
            return false;
        }

        if (parts.Length == 4 && !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out revision))
        {
            return false;
        }

        result = new SemanticVersion(major, minor, patch, revision, prerelease, buildMetadata);
        return true;
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;
        cmp = Revision.CompareTo(other.Revision);
        if (cmp != 0) return cmp;

        // Per SemVer 2.0: a normal release has higher precedence than a pre-release.
        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        var leftParts = Prerelease.Split('.');
        var rightParts = other.Prerelease.Split('.');
        var minLen = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < minLen; i++)
        {
            var l = leftParts[i];
            var r = rightParts[i];
            var lNumOk = long.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out var lNum);
            var rNumOk = long.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out var rNum);

            if (lNumOk && rNumOk)
            {
                cmp = lNum.CompareTo(rNum);
            }
            else if (lNumOk)
            {
                // Numeric identifiers always have lower precedence than non-numeric identifiers.
                cmp = -1;
            }
            else if (rNumOk)
            {
                cmp = 1;
            }
            else
            {
                cmp = string.CompareOrdinal(l, r);
            }

            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public bool Equals(SemanticVersion? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return CompareTo(other) == 0;
    }

    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    public override int GetHashCode()
    {
        return HashCode.Combine(Major, Minor, Patch, Revision, Prerelease);
    }

    public override string ToString() => NormalizedString;

    public static bool operator ==(SemanticVersion? left, SemanticVersion? right)
        => left is null ? right is null : left.Equals(right);

    public static bool operator !=(SemanticVersion? left, SemanticVersion? right)
        => !(left == right);

    public static bool operator <(SemanticVersion? left, SemanticVersion? right)
        => left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator >(SemanticVersion? left, SemanticVersion? right)
        => left is not null && left.CompareTo(right) > 0;

    public static bool operator <=(SemanticVersion? left, SemanticVersion? right)
        => left is null || left.CompareTo(right) <= 0;

    public static bool operator >=(SemanticVersion? left, SemanticVersion? right)
        => left is null ? right is null : left.CompareTo(right) >= 0;
}
