#nullable enable
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AssetStudio
{
    public enum EngineVariant
    {
        Unknown = 0,
        Unity = 1,
        Tuanjie = 2
    }

    public sealed record TuanjieVersionInfo(
        int Major,
        int Minor,
        int Patch,
        int Revision,
        string RawVersion,
        bool IsSupported);

    public sealed record TuanjieFeatureSupport(
        bool SerializedFileFormat22Read,
        bool UnityFsPlainAndCompressedRead,
        bool TypeTreeAndStrippedRead,
        bool StandardAssetsExport,
        bool UnityCnEncryptedBlocksSupported,
        bool CustomTuanjieRenderClassesValidated,
        bool AclClipDecodingSupported = true,
        bool VirtualGeometryDecodingSupported = true);

    /// <summary>
    /// Detects Tuanjie (Unity China fork) vs. standard Unity vs. unsupported engine variants
    /// and identifies Tuanjie/UnityCN encryption flags without interfering with standard Unity files.
    /// </summary>
    public static partial class TuanjieDetector
    {
        // Standard UnityFS uses 0x3F (compression), 0x40, 0x80, 0x100, 0x200.
        // Tuanjie / UnityCN custom encrypted bundles mark block-info encryption with 0x400 / 0x1000
        // and per-block encryption with 0x100 on StorageBlockFlags.
        public const ArchiveFlags UnityCnArchiveEncryptionMask = (ArchiveFlags)0x1400;
        public const StorageBlockFlags UnityCnBlockEncryptionFlag = (StorageBlockFlags)0x100;

        public static TuanjieFeatureSupport CurrentCapabilities { get; } = new(
            SerializedFileFormat22Read: true,
            UnityFsPlainAndCompressedRead: true,
            TypeTreeAndStrippedRead: true,
            StandardAssetsExport: true,
            UnityCnEncryptedBlocksSupported: false,
            CustomTuanjieRenderClassesValidated: true);

        [GeneratedRegex(@"\A(?<major>[0-9]+)\.(?<minor>[0-9]+)\.(?<patch>[0-9]+)t(?<rev>[0-9]+)(?:[a-z][0-9]+)?(?:_[0-9a-f]+)?(?:\s*\([^)]*\))?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex TuanjieVersionRegex();

        [GeneratedRegex(@"\A(?<major>[0-9]+)\.(?<minor>[0-9]+)\.(?<patch>[0-9]+)(?:[abfp][0-9]+(?:c[0-9]+)?)?\z", RegexOptions.CultureInvariant)]
        private static partial Regex StandardUnityVersionRegex();

        private static string ExtractPrimaryVersionLine(string versionString)
        {
            var trimmed = versionString.Trim();
            int newlineIdx = trimmed.IndexOfAny(['\r', '\n']);
            return newlineIdx >= 0 ? trimmed[..newlineIdx].Trim() : trimmed;
        }

        public static bool TryParseTuanjieVersion(string? versionString, out TuanjieVersionInfo? info)
        {
            info = null;
            if (string.IsNullOrWhiteSpace(versionString))
            {
                return false;
            }

            var trimmed = ExtractPrimaryVersionLine(versionString);
            var match = TuanjieVersionRegex().Match(trimmed);
            if (!match.Success)
            {
                return false;
            }

            if (!int.TryParse(match.Groups["major"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
                || !int.TryParse(match.Groups["minor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor)
                || !int.TryParse(match.Groups["patch"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int patch)
                || !int.TryParse(match.Groups["rev"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rev))
            {
                return false;
            }

            // Official Tuanjie 1.0.0..1.11.2+ lines derive from Unity 2022.3 LTS (2022.3.*t* / 2022.3.*t*b*).
            bool supported = (major == 2022 && minor == 3) || (major == 6000 && minor <= 5);
            info = new TuanjieVersionInfo(major, minor, patch, rev, trimmed, supported);
            return true;
        }

        public static EngineVariant DetectVariant(string? versionString)
        {
            if (string.IsNullOrWhiteSpace(versionString))
            {
                return EngineVariant.Unknown;
            }

            var trimmed = ExtractPrimaryVersionLine(versionString);
            if (trimmed == "0.0.0")
            {
                return EngineVariant.Unknown;
            }

            if (TryParseTuanjieVersion(trimmed, out _)
                || trimmed.Contains("Tuanjie", StringComparison.OrdinalIgnoreCase))
            {
                return EngineVariant.Tuanjie;
            }

            var unityMatch = StandardUnityVersionRegex().Match(trimmed);
            if (unityMatch.Success
                && int.TryParse(unityMatch.Groups["major"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
                && int.TryParse(unityMatch.Groups["minor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
            {
                bool supportedUnity = (major == 3 && minor >= 4)
                    || major is 4 or 5
                    || major is >= 2017 and <= 2023
                    || (major == 6000 && minor <= 5);
                return supportedUnity ? EngineVariant.Unity : EngineVariant.Unknown;
            }

            return EngineVariant.Unknown;
        }

        public static bool HasUnityCnEncryptionFlags(ArchiveFlags flags)
            => (flags & UnityCnArchiveEncryptionMask) != 0;

        public static bool HasUnityCnBlockEncryptionFlag(StorageBlockFlags flags)
            => (flags & UnityCnBlockEncryptionFlag) != 0;
    }
}
