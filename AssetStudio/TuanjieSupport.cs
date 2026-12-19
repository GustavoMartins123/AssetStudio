#nullable enable
using System;
using System.Collections.Generic;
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

    public enum FeatureSupportStatus
    {
        Supported = 0,
        Partial = 1,
        Experimental = 2,
        Unsupported = 3
    }

    public enum EngineGeneration
    {
        Unknown = 0,
        UnityLegacy = 1,
        Unity2017To2023 = 2,
        Unity6000 = 3,
        Unity6000_5 = 4,
        Unity7000Alpha = 5,
        Tuanjie1x = 6,
        Tuanjie6000 = 7,
        UnsupportedFuture = 8,
        Unity6000_7 = 9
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
        bool VirtualGeometryDecodingSupported = true,
        FeatureSupportStatus AclClipDecodingStatus = FeatureSupportStatus.Partial,
        FeatureSupportStatus VirtualGeometryDecodingStatus = FeatureSupportStatus.Partial);

    public sealed record FeatureCapabilityEntry(
        string FeatureId,
        FeatureSupportStatus Status,
        string Notes);

    public sealed record EngineCapabilityReport(
        EngineVariant Variant,
        EngineGeneration Generation,
        string RawVersion,
        SerializedFileFormatVersion? FormatVersion,
        uint? RawFormatVersion,
        AssetReadClassification Classification,
        FeatureSupportStatus OverallStatus,
        bool HasNonZeroHeaderReservedFlags,
        bool HasUnresolvedExternalTypeTrees,
        IReadOnlyList<FeatureCapabilityEntry> Capabilities,
        IReadOnlyList<string> Diagnostics);

    /// <summary>
    /// Detects Tuanjie (Unity China fork) vs. standard Unity vs. unsupported engine variants
    /// and identifies Tuanjie/UnityCN encryption flags without interfering with standard Unity files.
    /// </summary>
    public static partial class TuanjieDetector
    {
        // Standard UnityFS uses 0x3F (compression), 0x40, 0x80, 0x100, 0x200.
        // Tuanjie / UnityCN custom encrypted bundles mark block-info encryption with 0x400 / 0x1000
        // and per-block encryption with 0x100 on StorageBlockFlags.
        public const ArchiveFlags KnownStandardArchiveFlagsMask = (ArchiveFlags)0x3FF;
        public const StorageBlockFlags KnownStandardBlockFlagsMask = (StorageBlockFlags)0x7F;
        public const ArchiveFlags UnityCnArchiveEncryptionMask = (ArchiveFlags)0x1400;
        public const StorageBlockFlags UnityCnBlockEncryptionFlag = (StorageBlockFlags)0x100;

        public static TuanjieFeatureSupport CurrentCapabilities { get; } = new(
            SerializedFileFormat22Read: true,
            UnityFsPlainAndCompressedRead: true,
            TypeTreeAndStrippedRead: true,
            StandardAssetsExport: true,
            UnityCnEncryptedBlocksSupported: false,
            CustomTuanjieRenderClassesValidated: true,
            AclClipDecodingSupported: true,
            VirtualGeometryDecodingSupported: true,
            AclClipDecodingStatus: FeatureSupportStatus.Partial,
            VirtualGeometryDecodingStatus: FeatureSupportStatus.Partial);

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
                    || (major == 6000 && (minor <= 5 || minor == 7))
                    || (major == 7000 && minor == 0 && patch == 0 && string.Equals(stage, "a", StringComparison.Ordinal));
                return supportedUnity ? EngineVariant.Unity : EngineVariant.Unknown;
            }

            return EngineVariant.Unknown;
        }

        public static bool HasUnityCnEncryptionFlags(ArchiveFlags flags)
            => (flags & UnityCnArchiveEncryptionMask) != 0;

        public static bool HasUnityCnBlockEncryptionFlag(StorageBlockFlags flags)
            => (flags & UnityCnBlockEncryptionFlag) != 0;

        public static bool HasUnrecognizedArchiveFlags(ArchiveFlags flags)
            => (flags & ~(KnownStandardArchiveFlagsMask | UnityCnArchiveEncryptionMask)) != 0;

        public static bool HasUnrecognizedBlockFlags(StorageBlockFlags flags)
            => (flags & ~(KnownStandardBlockFlagsMask | UnityCnBlockEncryptionFlag)) != 0;

        public static string DescribeUnsupportedArchiveFlags(ArchiveFlags flags)
        {
            if (HasUnityCnEncryptionFlags(flags))
            {
                return $"Tuanjie/UnityCN archive encryption flags detected (0x{(uint)flags:X}).";
            }

            uint unknownBits = (uint)(flags & ~(KnownStandardArchiveFlagsMask | UnityCnArchiveEncryptionMask));
            if (unknownBits != 0)
            {
                return $"Unrecognized UnityFS archive flags 0x{unknownBits:X} (full flags 0x{(uint)flags:X}).";
            }

            return string.Empty;
        }

        /// <summary>
        /// Produces a structured compatibility and capability assessment for a Unity/Tuanjie engine version,
        /// serialized file format version, container flags, and header metadata.
        /// Explicitly marks partial/experimental capabilities and surfaces diagnostics for future or unsupported variants.
        /// </summary>
        public static EngineCapabilityReport AssessVersionAndFormat(
            string? versionString,
            uint? rawFormatVersion = null,
            ArchiveFlags archiveFlags = 0,
            StorageBlockFlags blockFlags = 0,
            ReadOnlySpan<byte> headerReserved = default,
            long headerUnknown = 0,
            bool hasEmbeddedTypeTrees = true,
            int unresolvedExternalTypeTreeCount = 0,
            long unreadMetadataByteCount = 0,
            bool hasNonZeroUnreadMetadataTrailer = false)
        {
            string raw = string.IsNullOrWhiteSpace(versionString) ? string.Empty : ExtractPrimaryVersionLine(versionString);
            var variant = DetectVariant(versionString);
            var capabilities = new List<FeatureCapabilityEntry>();
            var diagnostics = new List<string>();

            var classification = AssetReadClassification.Supported;
            SerializedFileFormatVersion? parsedFormat = null;
            bool formatUnsupported = false;
            bool formatCorrupt = false;

            if (rawFormatVersion.HasValue)
            {
                uint fmt = rawFormatVersion.Value;
                if (SerializedFile.TryClassifyFormatVersion(fmt, out var fmtClass, out var fmtReason))
                {
                    parsedFormat = (SerializedFileFormatVersion)fmt;
                }
                else
                {
                    classification = fmtClass;
                    formatCorrupt = fmtClass == AssetReadClassification.CorruptData;
                    formatUnsupported = !formatCorrupt;
                    diagnostics.Add(fmtReason);
                }
            }

            bool hasNonZeroReserved = headerUnknown != 0;
            if (!hasNonZeroReserved)
            {
                for (int i = 0; i < headerReserved.Length; i++)
                {
                    if (headerReserved[i] != 0)
                    {
                        hasNonZeroReserved = true;
                        break;
                    }
                }
            }

            if (hasNonZeroReserved)
            {
                diagnostics.Add($"SerializedFile header contains non-zero reserved/unknown fields (m_Unknown=0x{headerUnknown:X16}).");
            }

            bool hasEncryptionBarrier = HasUnityCnEncryptionFlags(archiveFlags) || HasUnityCnBlockEncryptionFlag(blockFlags);
            if (hasEncryptionBarrier)
            {
                string msg = HasUnityCnEncryptionFlags(archiveFlags)
                    ? DescribeUnsupportedArchiveFlags(archiveFlags)
                    : $"Tuanjie/UnityCN per-block encryption flag detected (0x{(ushort)blockFlags:X}).";
                diagnostics.Add(msg);
            }

            if (HasUnrecognizedArchiveFlags(archiveFlags))
            {
                diagnostics.Add(DescribeUnsupportedArchiveFlags(archiveFlags));
            }

            if (HasUnrecognizedBlockFlags(blockFlags))
            {
                ushort unknownBlockBits = (ushort)(blockFlags & ~(KnownStandardBlockFlagsMask | UnityCnBlockEncryptionFlag));
                diagnostics.Add($"Unrecognized UnityFS storage block flags 0x{unknownBlockBits:X} (full flags 0x{(ushort)blockFlags:X}).");
            }

            if (unresolvedExternalTypeTreeCount > 0)
            {
                diagnostics.Add($"{unresolvedExternalTypeTreeCount} type(s) reference extracted TypeTree blocks not yet resolved from an external archive.");
            }

            if (hasNonZeroUnreadMetadataTrailer && unreadMetadataByteCount > 0)
            {
                diagnostics.Add($"SerializedFile metadata contains {unreadMetadataByteCount} unread non-zero trailing byte(s); unrecognized format trailer fields may be present.");
            }

            EngineGeneration generation;
            FeatureSupportStatus overall;

            if (formatCorrupt)
            {
                generation = EngineGeneration.Unknown;
                overall = FeatureSupportStatus.Unsupported;
                capabilities.Add(new FeatureCapabilityEntry("SerializedFileFormat", FeatureSupportStatus.Unsupported, "Corrupt serialized file format version."));
            }
            else if (formatUnsupported)
            {
                generation = EngineGeneration.UnsupportedFuture;
                overall = FeatureSupportStatus.Unsupported;
                capabilities.Add(new FeatureCapabilityEntry("SerializedFileFormat", FeatureSupportStatus.Unsupported, $"Format version {rawFormatVersion} is outside supported set (2-3, 5-23, 26, 28)."));
            }
            else if (variant == EngineVariant.Tuanjie)
            {
                if (TryParseTuanjieVersion(raw, out var tj) && tj != null && tj.IsSupported)
                {
                    bool isTuanjie6000 = tj.Major == 6000;
                    generation = isTuanjie6000 ? EngineGeneration.Tuanjie6000 : EngineGeneration.Tuanjie1x;
                    overall = hasEncryptionBarrier
                        ? FeatureSupportStatus.Unsupported
                        : (isTuanjie6000 ? FeatureSupportStatus.Partial : FeatureSupportStatus.Supported);

                    capabilities.Add(new FeatureCapabilityEntry(
                        "SerializedFileFormat22",
                        FeatureSupportStatus.Supported,
                        "Tuanjie serialized files (format 22) and plain/LZ4/LZMA UnityFS bundles."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "CoreAssetBinaryExact",
                        isTuanjie6000 ? FeatureSupportStatus.Partial : FeatureSupportStatus.Supported,
                        isTuanjie6000
                            ? "Unity 6000-based Tuanjie branch has not been verified against real editor fixtures."
                            : "Exact binary consumption verified on Tuanjie 1.x Renderer, Mesh, Texture2D, and AnimationClip layouts."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "AclClipDecoding",
                        FeatureSupportStatus.Partial,
                        "Single-segment ACL QVVF and scalar tracks (inline and m_StreamingInfo) supported; multi-segment ACL v2.x clips return explicit diagnostics."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "VirtualGeometryDecoding",
                        FeatureSupportStatus.Partial,
                        "VGPackedHierarchyNode (8x52B slots), VGPageStreamingInfo, and synthetic TVGP cluster pages supported; native Tuanjie GPU virtual-geometry cluster bitstream remains unverified."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "UnityCnEncryptedBlocks",
                        FeatureSupportStatus.Unsupported,
                        "Tuanjie/UnityCN encrypted archive/block flags (0x400/0x1000/0x100) are detected and rejected with explicit diagnostics."));

                    if (isTuanjie6000)
                    {
                        diagnostics.Add($"Tuanjie 6000-based version '{raw}' is treated as partial/experimental until real editor fixtures are validated.");
                    }
                }
                else
                {
                    generation = EngineGeneration.UnsupportedFuture;
                    classification = AssetReadClassification.VersionIncompatible;
                    overall = FeatureSupportStatus.Unsupported;
                    diagnostics.Add($"Unsupported or future Tuanjie version '{raw}'.");
                    capabilities.Add(new FeatureCapabilityEntry("TuanjieVersion", FeatureSupportStatus.Unsupported, $"Tuanjie version '{raw}' is outside supported Tuanjie 1.x / 2022.3.*t* / 6000.0-6000.5*t* lines."));
                }
            }
            else if (variant == EngineVariant.Unity)
            {
                var m = StandardUnityVersionRegex().Match(raw);
                int major = m.Success && int.TryParse(m.Groups["major"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mj) ? mj : 0;
                int minor = m.Success && int.TryParse(m.Groups["minor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mn) ? mn : 0;

                if (major == 7000 || parsedFormat == SerializedFileFormatVersion.SharedTypeTrees)
                {
                    generation = EngineGeneration.Unity7000Alpha;
                    overall = FeatureSupportStatus.Partial;
                    capabilities.Add(new FeatureCapabilityEntry(
                        "SharedTypeTreesFormat28",
                        FeatureSupportStatus.Supported,
                        "Format 28 shared TypeTree table (tthm data version 35) and subtree expansion verified against 7000.0.0a22 fixture."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "CoreAssetSerialization7000",
                        FeatureSupportStatus.Supported,
                        "Verified exact binary consumption for Mesh, Texture2D, AnimationClip (MuscleClipBlob + DiscreteCurves), MeshRenderer, and SkinnedMeshRenderer."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "Experimental7000ClassLayouts",
                        FeatureSupportStatus.Experimental,
                        "Unity 7000.0 alpha class layouts outside committed core fixtures remain experimental."));
                    if (!hasEmbeddedTypeTrees)
                    {
                        diagnostics.Add("Unity 7000.0 alpha file without embedded TypeTrees: unverified 7000.0 class layouts outside core fixtures may degrade.");
                    }
                }
                else if ((major == 6000 && minor == 7) || parsedFormat == SerializedFileFormatVersion.SharedTypeTreesFormat26)
                {
                    generation = EngineGeneration.Unity6000_7;
                    overall = unresolvedExternalTypeTreeCount > 0 ? FeatureSupportStatus.Partial : FeatureSupportStatus.Supported;
                    capabilities.Add(new FeatureCapabilityEntry(
                        "SharedTypeTreesFormat26",
                        unresolvedExternalTypeTreeCount > 0 ? FeatureSupportStatus.Partial : FeatureSupportStatus.Supported,
                        "Format 26 shared TypeTree table (tthm data version 33) and 8-byte shader/compute bindings verified against Unity 6000.7.1f1 fixture."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "CoreAssetSerialization6000_7",
                        FeatureSupportStatus.Supported,
                        "Verified exact binary consumption for Mesh, Texture2D, AudioClip, Shader, ComputeShader (8-byte Binding), AnimationClip, TextAsset, Font, and MonoBehaviour."));
                }
                else if ((major == 6000 && minor == 5) || parsedFormat == SerializedFileFormatVersion.ExtractableTypeTree)
                {
                    generation = EngineGeneration.Unity6000_5;
                    overall = unresolvedExternalTypeTreeCount > 0 ? FeatureSupportStatus.Partial : FeatureSupportStatus.Supported;
                    capabilities.Add(new FeatureCapabilityEntry(
                        "ExtractableTypeTreeFormat23",
                        unresolvedExternalTypeTreeCount > 0 ? FeatureSupportStatus.Partial : FeatureSupportStatus.Supported,
                        "Format 23 inline and external 'tthm' TypeTree blocks verified against Unity 6000.5 fixtures."));
                    capabilities.Add(new FeatureCapabilityEntry(
                        "CoreAssetSerialization6000_5",
                        FeatureSupportStatus.Supported,
                        "Verified exact binary consumption for Renderer (MeshLod + MaskInteraction), Mesh (MeshLodInfo), Texture2D, and AnimationClip (GenericBinding.metaData)."));
                }
                else if (major == 6000)
                {
                    generation = EngineGeneration.Unity6000;
                    overall = FeatureSupportStatus.Supported;
                    capabilities.Add(new FeatureCapabilityEntry(
                        "Unity6000Serialization",
                        FeatureSupportStatus.Supported,
                        "Verified exact binary consumption across Unity 6000.0-6000.4 core classes."));
                }
                else if (major >= 2017)
                {
                    generation = EngineGeneration.Unity2017To2023;
                    overall = FeatureSupportStatus.Supported;
                    capabilities.Add(new FeatureCapabilityEntry(
                        "StandardUnitySerialization",
                        FeatureSupportStatus.Supported,
                        "Standard Unity 2017.x-2023.x serialization."));
                }
                else
                {
                    generation = EngineGeneration.UnityLegacy;
                    overall = FeatureSupportStatus.Supported;
                    capabilities.Add(new FeatureCapabilityEntry(
                        "LegacyUnitySerialization",
                        FeatureSupportStatus.Supported,
                        "Standard Unity 3.4-5.x serialization."));
                }
            }
            else
            {
                bool looksFutureUnity = LooksLikeFutureStandardUnityVersion(raw);
                generation = looksFutureUnity ? EngineGeneration.UnsupportedFuture : EngineGeneration.Unknown;
                if (looksFutureUnity)
                {
                    classification = AssetReadClassification.VersionIncompatible;
                    overall = FeatureSupportStatus.Unsupported;
                    diagnostics.Add($"Future or unsupported Unity version '{raw}' is outside the verified range (3.4-5.x, 2017-2023, 6000.0-6000.5, 7000.0.0a*).");
                    capabilities.Add(new FeatureCapabilityEntry("EngineVersion", FeatureSupportStatus.Unsupported, $"Version '{raw}' is newer than verified Unity 6000.5 / 7000.0.0a* support."));
                }
                else
                {
                    overall = raw == "0.0.0" || raw.Length == 0
                        ? FeatureSupportStatus.Partial
                        : FeatureSupportStatus.Unsupported;
                    if (raw == "0.0.0" || raw.Length == 0)
                    {
                        diagnostics.Add("Engine version string is stripped ('0.0.0' or empty); binary layout relies on format version and/or external TypeTree schemas.");
                    }
                    else
                    {
                        classification = AssetReadClassification.VersionIncompatible;
                        diagnostics.Add($"Unrecognized engine version string '{raw}'.");
                    }
                }
            }

            if (hasEncryptionBarrier || HasUnrecognizedArchiveFlags(archiveFlags) || HasUnrecognizedBlockFlags(blockFlags))
            {
                if (overall == FeatureSupportStatus.Supported)
                {
                    overall = hasEncryptionBarrier ? FeatureSupportStatus.Unsupported : FeatureSupportStatus.Partial;
                }
            }
            else if (hasNonZeroReserved || hasNonZeroUnreadMetadataTrailer)
            {
                if (overall == FeatureSupportStatus.Supported)
                {
                    overall = FeatureSupportStatus.Partial;
                }
            }

            return new EngineCapabilityReport(
                Variant: variant,
                Generation: generation,
                RawVersion: raw,
                FormatVersion: parsedFormat,
                RawFormatVersion: rawFormatVersion,
                Classification: classification,
                OverallStatus: overall,
                HasNonZeroHeaderReservedFlags: hasNonZeroReserved,
                HasUnresolvedExternalTypeTrees: unresolvedExternalTypeTreeCount > 0,
                Capabilities: capabilities,
                Diagnostics: diagnostics);
        }

        private static bool LooksLikeFutureStandardUnityVersion(string trimmed)
        {
            var m = StandardUnityVersionRegex().Match(trimmed);
            if (!m.Success
                || !int.TryParse(m.Groups["major"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
                || !int.TryParse(m.Groups["minor"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
            {
                return false;
            }

            return (major == 6000 && minor > 5 && minor != 7)
                || major >= 7000
                || major is > 2023 and < 6000;
        }
    }
}
