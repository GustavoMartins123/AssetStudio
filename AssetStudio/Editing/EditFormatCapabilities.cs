using System;
using System.Globalization;

namespace AssetStudio;

internal static class EditFormatCapabilities
{
    internal static bool SupportsUnityFS(uint version) => version is 6 or 7 or 8 or 9;

    public static bool SupportsUnityWebOrRaw(uint formatVersion) => formatVersion is 1 or 2 or 3 or 4 or 6;

    internal static bool SupportsSerializedFile(SerializedFileFormatVersion format) => format is
        SerializedFileFormatVersion.Unknown_2
        or SerializedFileFormatVersion.Unknown_3
        or (>= SerializedFileFormatVersion.Unknown_5 and <= SerializedFileFormatVersion.ExtractableTypeTree)
        or SerializedFileFormatVersion.SharedTypeTreesFormat26
        or SerializedFileFormatVersion.SharedTypeTrees;

    internal static bool IsStrippedEngineVersion(string? unityVersion)
        => string.Equals(unityVersion?.Trim(), "0.0.0", StringComparison.Ordinal);

    internal static bool SupportsEngine(string? unityVersion, SerializedFileFormatVersion format, out bool isTuanjie)
    {
        isTuanjie = TuanjieDetector.TryParseTuanjieVersion(unityVersion, out var tuanjie);
        if (!SupportsSerializedFile(format)) return false;
        if (isTuanjie)
            return tuanjie is { IsSupported: true } && format is
                SerializedFileFormatVersion.LargeFilesSupport or SerializedFileFormatVersion.ExtractableTypeTree;

        if (format < SerializedFileFormatVersion.Unknown_7)
        {
            if (string.IsNullOrWhiteSpace(unityVersion) || IsStrippedEngineVersion(unityVersion))
                return true;

            if (!SerializedFile.IsStandardReleaseVersion(unityVersion))
                return false;

            if (!TryParseMajorMinor(unityVersion, out int legacyMajor, out int legacyMinor))
                return false;

            return legacyMajor is 1 or 2 || (legacyMajor == 3 && legacyMinor == 0);
        }

        if (IsStrippedEngineVersion(unityVersion))
        {
            return format is >= SerializedFileFormatVersion.Unknown_7 and <= SerializedFileFormatVersion.ExtractableTypeTree;
        }

        if (string.IsNullOrWhiteSpace(unityVersion) || !SerializedFile.IsStandardReleaseVersion(unityVersion))
            return false;

        if (!TryParseMajorMinor(unityVersion, out int major, out int minor))
            return false;

        return format switch
        {
            SerializedFileFormatVersion.SharedTypeTreesFormat26 => major == 6000 && minor == 7,
            SerializedFileFormatVersion.SharedTypeTrees => major == 7000 && minor == 0,
            SerializedFileFormatVersion.LargeFilesSupport or SerializedFileFormatVersion.ExtractableTypeTree =>
                major is >= 2019 and <= 2023 || (major == 6000 && minor <= 9),
            >= SerializedFileFormatVersion.Unknown_7 and <= SerializedFileFormatVersion.StoresTypeDependencies =>
                major is 3 or 4 or 5 || (major is >= 2017 and <= 2020),
            _ => false
        };
    }

    private static bool TryParseMajorMinor(string unityVersion, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        var version = unityVersion.AsSpan();
        int first = version.IndexOf('.');
        if (first <= 0 || first + 1 >= version.Length)
            return false;
        var rest = version[(first + 1)..];
        int second = rest.IndexOf('.');
        if (second <= 0)
            return false;
        return int.TryParse(version[..first], NumberStyles.None, CultureInfo.InvariantCulture, out major)
            && int.TryParse(rest[..second], NumberStyles.None, CultureInfo.InvariantCulture, out minor);
    }

    internal static bool SupportsBigEndianText(SerializedFileFormatVersion format) => SupportsSerializedFile(format);

    internal static bool SupportsBigEndianSerializedFile(SerializedFileFormatVersion format) => SupportsSerializedFile(format);

    internal static bool UsesSharedTypeTrees(SerializedFileFormatVersion format) => format is
        SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees;
}
