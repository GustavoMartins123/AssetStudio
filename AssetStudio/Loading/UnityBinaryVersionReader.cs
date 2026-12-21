using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace AssetStudio;

internal static class UnityBinaryVersionReader
{
    private static readonly Regex UnityVersionWithSuffixRegex = new Regex(
        @"^(?<major>\d+)\.(?<minor>\d+)\.(?<build>\d+)(?<suffix>[abcfpt]\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UnityVersionNumericRegex = new Regex(
        @"^(?<major>\d+)\.(?<minor>\d+)\.(?<build>\d+)(?:\.\d+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string TryReadUnityVersionFromFileVersionInfo(string binaryPath)
    {
        if (string.IsNullOrEmpty(binaryPath) || !File.Exists(binaryPath))
        {
            return "";
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(binaryPath);
            var fromNative = TryNormalizeUnityVersionFromFileVersionInfo(
                info.ProductVersion,
                info.FileVersion,
                info.FileMajorPart,
                info.FileMinorPart,
                info.FileBuildPart);
            if (!string.IsNullOrEmpty(fromNative))
            {
                return fromNative;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Could not infer Unity version via FileVersionInfo from {binaryPath}: {ex.Message}");
        }

        // On Linux/macOS FileVersionInfo does not parse native Win32 PE
        // VS_VERSION_INFO resources from UnityPlayer.dll / game .exe binaries.
        return TryReadUnityVersionFromPeResource(binaryPath);
    }

    internal static string TryReadUnityVersionFromPeResource(string binaryPath) =>
        PeVersionResource.ReadUnityVersion(binaryPath);

    internal static string TryNormalizeUnityVersionFromFileVersionInfo(
        string? productVersion,
        string? fileVersion,
        int fileMajorPart,
        int fileMinorPart,
        int fileBuildPart)
    {
        var normalized = TryNormalizeUnityVersionToken(productVersion);
        if (!string.IsNullOrEmpty(normalized))
        {
            return normalized;
        }

        normalized = TryNormalizeUnityVersionToken(fileVersion);
        if (!string.IsNullOrEmpty(normalized))
        {
            return normalized;
        }

        if (IsPlausibleUnityMajorVersion(fileMajorPart) && fileMinorPart >= 0 && fileBuildPart >= 0)
        {
            return $"{fileMajorPart}.{fileMinorPart}.{fileBuildPart}f1";
        }

        return "";
    }

    private static string TryNormalizeUnityVersionToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        var trimmed = raw.Trim();
        var splitIdx = trimmed.IndexOfAny(new[] { ' ', '\t', '(', '_' });
        var token = (splitIdx > 0 ? trimmed.Substring(0, splitIdx) : trimmed).Trim();
        if (string.IsNullOrEmpty(token))
        {
            return "";
        }

        var suffixMatch = UnityVersionWithSuffixRegex.Match(token);
        if (suffixMatch.Success
            && int.TryParse(suffixMatch.Groups["major"].Value, out var suffixedMajor)
            && IsPlausibleUnityMajorVersion(suffixedMajor))
        {
            return $"{suffixedMajor}.{suffixMatch.Groups["minor"].Value}.{suffixMatch.Groups["build"].Value}{suffixMatch.Groups["suffix"].Value.ToLowerInvariant()}";
        }

        var numericMatch = UnityVersionNumericRegex.Match(token);
        if (numericMatch.Success
            && int.TryParse(numericMatch.Groups["major"].Value, out var numericMajor)
            && IsPlausibleUnityMajorVersion(numericMajor))
        {
            return $"{numericMajor}.{numericMatch.Groups["minor"].Value}.{numericMatch.Groups["build"].Value}f1";
        }

        return "";
    }

    private static bool IsPlausibleUnityMajorVersion(int major)
    {
        return (major >= 4 && major <= 5)
            || (major >= 2017 && major <= 2030)
            || (major >= 6000 && major <= 9999);
    }

    internal static bool IsConcreteUnityVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var trimmed = version.Trim();
        if (trimmed.StartsWith("0.0.0", StringComparison.Ordinal)
            || trimmed.Contains('x', StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrEmpty(TryNormalizeUnityVersionToken(trimmed));
    }
}
