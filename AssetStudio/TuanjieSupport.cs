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

        [GeneratedRegex(@"\ATuanjie[\s\-_]+v?(?<major>[0-9]+)\.(?<minor>[0-9]+)(?:\.(?<patch>[0-9]+))?(?:[abfp](?<rev>[0-9]+))?(?:_[0-9a-f]+)?(?:\s*\((?<inner>[^)]*)\))?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex TuanjieProductVersionRegex();

        [GeneratedRegex(@"\A(?<major>[0-9]+)\.(?<minor>[0-9]+)\.(?<patch>[0-9]+)(?:(?<stage>[abfp])(?<rev>[0-9]+)(?:c[0-9]+)?)?(?:_[0-9a-f]+)?\z", RegexOptions.CultureInvariant)]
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
            if (match.Success)
            {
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

            var productMatch = TuanjieProductVersionRegex().Match(trimmed);
            if (!productMatch.Success)
            {
                return false;
            }

            var inner = productMatch.Groups["inner"].Value.Trim();
            if (inner.Length > 0)
            {
                var innerMatch = TuanjieVersionRegex().Match(inner);
                if (innerMatch.Success
                    && int.TryParse(innerMatch.Groups["major"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int innerMajor)
                    && int.TryParse(innerMatch.Groups["minor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int innerMinor)
                    && int.TryParse(innerMatch.Groups["patch"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int innerPatch)
                    && int.TryParse(innerMatch.Groups["rev"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int innerRev))
                {
                    bool innerSupported = (innerMajor == 2022 && innerMinor == 3) || (innerMajor == 6000 && innerMinor <= 5);
                    info = new TuanjieVersionInfo(innerMajor, innerMinor, innerPatch, innerRev, trimmed, innerSupported);
                    return true;
                }
            }

            if (!int.TryParse(productMatch.Groups["major"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pMajor)
                || !int.TryParse(productMatch.Groups["minor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pMinor))
            {
                return false;
            }

            int pPatch = 0;
            if (productMatch.Groups["patch"].Success
                && !int.TryParse(productMatch.Groups["patch"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pPatch))
            {
                return false;
            }

            int pRev = 0;
            if (productMatch.Groups["rev"].Success
                && !int.TryParse(productMatch.Groups["rev"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pRev))
            {
                return false;
            }

            // Explicit Tuanjie 1.x product versions (e.g. "Tuanjie 1.11.2") derive from Unity 2022.3 LTS.
            info = new TuanjieVersionInfo(pMajor, pMinor, pPatch, pRev, trimmed, pMajor == 1);
            return true;
        }

        /// <summary>
        /// Maps a Tuanjie 1.x product version (e.g. "Tuanjie 1.11.2" parsed as [1, 11, 2, 0])
        /// to its underlying Unity 2022.3 LTS binary layout version.
        /// Standard Unity versions and Unity-derived Tuanjie strings (e.g. "2022.3.62t19") are returned unchanged.
        /// </summary>
        public static int[] MapToUnityBaseVersion(string? unityVersion, int[] rawVersion)
        {
            if (rawVersion == null || rawVersion.Length == 0 || rawVersion[0] >= 2017)
            {
                return rawVersion ?? Array.Empty<int>();
            }

            if (!TryParseTuanjieVersion(unityVersion, out var parsed) || parsed == null)
            {
                return rawVersion;
            }

            if (parsed.Major >= 2017)
            {
                return [parsed.Major, parsed.Minor, parsed.Patch, parsed.Revision];
            }

            if (parsed.Major == 1)
            {
                // Tuanjie 1.0..1.2 derive from Unity 2022.3.2+, Tuanjie 1.3..1.11+ from Unity 2022.3.48..62+.
                int mappedPatch = parsed.Minor >= 3 ? 62 : 2;
                return [2022, 3, mappedPatch, parsed.Patch];
            }

            return rawVersion;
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
                && int.TryParse(unityMatch.Groups["minor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor)
                && int.TryParse(unityMatch.Groups["patch"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int patch))
            {
                var stage = unityMatch.Groups["stage"].Value;
                bool supportedUnity = (major == 3 && minor >= 4)
                    || major is 4 or 5
                    || major is >= 2017 and <= 2023
                    || (major == 6000 && minor <= 5)
                    || (major == 7000 && minor == 0 && patch == 0 && string.Equals(stage, "a", StringComparison.Ordinal));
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
