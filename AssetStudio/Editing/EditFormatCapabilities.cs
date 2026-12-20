using System;
using System.Globalization;

namespace AssetStudio;

internal static class EditFormatCapabilities
{
    internal static bool SupportsUnityFS(uint version) => version is 6 or 7 or 8 or 9;

    internal static bool SupportsSerializedFile(SerializedFileFormatVersion format) => format is
        SerializedFileFormatVersion.LargeFilesSupport or SerializedFileFormatVersion.ExtractableTypeTree
        or SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees;

    internal static bool SupportsEngine(string unityVersion, SerializedFileFormatVersion format, out bool isTuanjie)
    {
        isTuanjie = TuanjieDetector.TryParseTuanjieVersion(unityVersion, out var tuanjie);
        if (!SupportsSerializedFile(format)) return false;
        if (isTuanjie)
            return tuanjie is { IsSupported: true } && format is
                SerializedFileFormatVersion.LargeFilesSupport or SerializedFileFormatVersion.ExtractableTypeTree;

        if (string.IsNullOrWhiteSpace(unityVersion) || !SerializedFile.IsStandardReleaseVersion(unityVersion))
            return false;

        var version = unityVersion.AsSpan();
        int first = version.IndexOf('.');
        var rest = version[(first + 1)..];
        if (!int.TryParse(version[..first], NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            || !int.TryParse(rest[..rest.IndexOf('.')], NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
            return false;

        return format switch
        {
            SerializedFileFormatVersion.SharedTypeTreesFormat26 => major == 6000 && minor == 7,
            SerializedFileFormatVersion.SharedTypeTrees => major == 7000 && minor == 0,
            SerializedFileFormatVersion.LargeFilesSupport or SerializedFileFormatVersion.ExtractableTypeTree =>
                major is >= 2019 and <= 2023 || major == 6000 && minor <= 9,
            _ => false
        };
    }

    internal static bool SupportsBigEndianText(SerializedFileFormatVersion format) => SupportsSerializedFile(format);

    internal static bool SupportsBigEndianSerializedFile(SerializedFileFormatVersion format) => SupportsSerializedFile(format);

    internal static bool UsesSharedTypeTrees(SerializedFileFormatVersion format) => format is
        SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees;
}
