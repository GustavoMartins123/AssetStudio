#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Auxiliary
{
    /// <summary>
    /// Built-in optional external middleware module for 2D middleware formats (Spine 2D, Live2D Cubism,
    /// DragonBones), localization catalogs (Gettext MO/PO, CSV/TSV, ARB/JSON), and non-destructive
    /// binary preservation for unknown or binary files.
    /// </summary>
    public sealed class AuxiliaryDataModule : IExternalMiddlewareModule
    {
        public const string DefaultModuleId = "external-auxiliary";

        public const string SpineJsonFormatId = "auxiliary.2d.spine-json";
        public const string SpineBinaryFormatId = "auxiliary.2d.spine-binary";
        public const string Live2DModel3FormatId = "auxiliary.2d.live2d-model3";
        public const string Live2DMoc3FormatId = "auxiliary.2d.live2d-moc3";
        public const string DragonBonesFormatId = "auxiliary.2d.dragonbones";
        public const string LocalizationMoFormatId = "auxiliary.localization.mo";
        public const string LocalizationPoFormatId = "auxiliary.localization.po";
        public const string LocalizationCsvFormatId = "auxiliary.localization.csv";
        public const string LocalizationTsvFormatId = "auxiliary.localization.tsv";
        public const string LocalizationArbFormatId = "auxiliary.localization.arb";
        public const string LocalizationJsonFormatId = "auxiliary.localization.json";
        public const string UnknownBinaryFormatId = "auxiliary.unknown-binary";

        public AuxiliaryDataModule()
        {
            Detector = new AuxiliaryResourceDetector();
            ContainerReader = new AuxiliaryContainerReader();
            Exporter = new AuxiliaryResourceExporter();
        }

        public string ModuleId => DefaultModuleId;

        public string DisplayName => "External 2D, Localization & Auxiliary Data";

        public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
            ModuleName: "External 2D, Localization & Auxiliary Data",
            LicenseSpdx: "MIT",
            Redistributable: true,
            RequiresExternalSdk: false,
            Notes: "Pure-C# non-destructive inspector and metadata exporter for Spine 2D JSON/binary headers, Live2D Cubism model3/moc3 headers, DragonBones JSON, Gettext MO/PO, CSV/TSV/ARB/JSON localization catalogs, and raw-binary preservation fallback. No native code or proprietary SDK required.",
            UsesNativeCode: false);

        public ExternalModuleCapability Capabilities =>
            ExternalModuleCapability.Detection
            | ExternalModuleCapability.ContainerInspection
            | ExternalModuleCapability.MetadataExport;

        public IExternalResourceDetector Detector { get; }
        public IExternalContainerReader ContainerReader { get; }
        public IExternalAudioDecoder? AudioDecoder => null;
        public IExternalResourcePreviewer? Previewer => null;
        public IExternalResourceExporter Exporter { get; }

        /// <summary>
        /// Inspects a file on disk using O(1) size limits and guarantees unknown or binary files
        /// are preserved intact with SHA-256 and hex preview rather than discarded or misdecoded.
        /// </summary>
        public static AuxiliaryInspectionResult InspectFile(
            string filePath,
            ExternalResourceLimits? limits = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path cannot be null or empty.", nameof(filePath));
            }

            limits ??= ExternalResourceLimits.Default;
            var info = new FileInfo(Path.GetFullPath(filePath));
            if (!info.Exists)
            {
                throw new FileNotFoundException($"Auxiliary file not found: '{filePath}'.", filePath);
            }

            limits.EnsureWithinSizeLimit(info.Length, info.Name);
            byte[] rawBytes = File.ReadAllBytes(info.FullName);
            return InspectBytes(rawBytes, info.Name, limits);
        }

        /// <summary>
        /// Inspects raw bytes of an auxiliary file. Any unknown or binary file that cannot be
        /// safely validated is ALWAYS returned as <see cref="AuxiliaryFormatKind.UnknownBinary"/>
        /// with intact raw bytes, SHA-256 digest, hex preview, and an explicit diagnostic.
        /// </summary>
        public static AuxiliaryInspectionResult InspectBytes(
            byte[] rawBytes,
            string fileName,
            ExternalResourceLimits? limits = null)
        {
            ArgumentNullException.ThrowIfNull(rawBytes);
            limits ??= ExternalResourceLimits.Default;
            fileName ??= string.Empty;

            limits.EnsureWithinSizeLimit(rawBytes.Length, fileName);

            string ext = ExternalDiscoveryInput.NormalizeExtension(fileName);
            string lowerName = fileName.ToLowerInvariant();

            // 1. Binary signature formats first (Gettext MO, Live2D MOC3, Spine Binary .skel)
            if (LocalizationTableParser.IsGettextMoHeader(rawBytes, out _))
            {
                if (LocalizationTableParser.TryParseGettextMo(rawBytes, limits, fileName, out var moSummary, out string? moError)
                    && moSummary != null)
                {
                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = AuxiliaryFormatKind.LocalizationTable,
                        FormatId = LocalizationMoFormatId,
                        DisplayName = moSummary.FormatName,
                        Localization = moSummary,
                        Metadata = BuildLocalizationMetadata(moSummary),
                        Diagnostics = moSummary.Diagnostics
                    };
                }

                return PreserveUnknownBinary(
                    rawBytes,
                    fileName,
                    moError ?? "Gettext .mo binary could not be parsed cleanly; preserved raw binary intact.",
                    "GETTEXT_MO");
            }

            if (Format2DInspector.IsMoc3Header(rawBytes))
            {
                if (Format2DInspector.TryInspectLive2DMoc3(rawBytes, fileName, limits, out var mocSummary, out string? mocError)
                    && mocSummary != null)
                {
                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = AuxiliaryFormatKind.Live2DModel3,
                        FormatId = Live2DMoc3FormatId,
                        DisplayName = mocSummary.FormatName,
                        Format2D = mocSummary,
                        BinaryPreservation = mocSummary.BinaryPreservation,
                        Metadata = BuildFormat2DMetadata(mocSummary),
                        Diagnostics = mocSummary.Diagnostics
                    };
                }

                return PreserveUnknownBinary(
                    rawBytes,
                    fileName,
                    mocError ?? "MOC3 header inspection failed; preserved raw binary intact.",
                    "MOC3");
            }

            if (ext.Equals(".skel", StringComparison.OrdinalIgnoreCase))
            {
                if (Format2DInspector.TryInspectSpineBinary(rawBytes, fileName, limits, out var spineBin, out string? spineErr)
                    && spineBin != null)
                {
                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = AuxiliaryFormatKind.Spine2D,
                        FormatId = SpineBinaryFormatId,
                        DisplayName = spineBin.FormatName,
                        Format2D = spineBin,
                        BinaryPreservation = spineBin.BinaryPreservation,
                        Metadata = BuildFormat2DMetadata(spineBin),
                        Diagnostics = spineBin.Diagnostics
                    };
                }

                return PreserveUnknownBinary(
                    rawBytes,
                    fileName,
                    spineErr ?? "Unrecognized .skel binary layout; preserved raw binary intact.",
                    "SPINE_SKEL");
            }

            // 2. Strict UTF-8 safety gate: NEVER attempt text parsing on binary payloads.
            if (!BinarySafetyClassifier.IsSafeUtf8Text(rawBytes, out string? binaryReason))
            {
                return PreserveUnknownBinary(
                    rawBytes,
                    fileName,
                    $"Binary payload preserved without text decoding ({binaryReason}).");
            }

            // 3. Text-based 2D formats (.model3.json, .skel.json, _ske.json, _tex.json, or JSON matching 2D schema)
            if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                if (Format2DInspector.TryInspectJson2D(rawBytes, fileName, limits, out var f2dSummary, out _)
                    && f2dSummary != null)
                {
                    string formatId = f2dSummary.FormatKind switch
                    {
                        AuxiliaryFormatKind.Spine2D => SpineJsonFormatId,
                        AuxiliaryFormatKind.Live2DModel3 => Live2DModel3FormatId,
                        AuxiliaryFormatKind.DragonBones => DragonBonesFormatId,
                        _ => UnknownBinaryFormatId
                    };

                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = f2dSummary.FormatKind,
                        FormatId = formatId,
                        DisplayName = f2dSummary.FormatName,
                        Format2D = f2dSummary,
                        Metadata = BuildFormat2DMetadata(f2dSummary),
                        Diagnostics = f2dSummary.Diagnostics
                    };
                }

                if (LocalizationTableParser.TryParseJsonOrArb(rawBytes, isArb: false, limits, fileName, out var jsonLoc, out _)
                    && jsonLoc != null)
                {
                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = AuxiliaryFormatKind.LocalizationTable,
                        FormatId = LocalizationJsonFormatId,
                        DisplayName = jsonLoc.FormatName,
                        Localization = jsonLoc,
                        Metadata = BuildLocalizationMetadata(jsonLoc),
                        Diagnostics = jsonLoc.Diagnostics
                    };
                }
            }

            // 4. Text-based localization formats (.po, .arb, .csv, .tsv)
            if (ext.Equals(".po", StringComparison.OrdinalIgnoreCase))
            {
                if (LocalizationTableParser.TryParseGettextPo(rawBytes, limits, fileName, out var poSummary, out string? poError)
                    && poSummary != null)
                {
                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = AuxiliaryFormatKind.LocalizationTable,
                        FormatId = LocalizationPoFormatId,
                        DisplayName = poSummary.FormatName,
                        Localization = poSummary,
                        Metadata = BuildLocalizationMetadata(poSummary),
                        Diagnostics = poSummary.Diagnostics
                    };
                }

                return PreserveUnknownBinary(
                    rawBytes,
                    fileName,
                    poError ?? "Failed to validate Gettext .po catalog; raw payload preserved intact.");
            }

            if (ext.Equals(".arb", StringComparison.OrdinalIgnoreCase))
            {
                if (LocalizationTableParser.TryParseJsonOrArb(rawBytes, isArb: true, limits, fileName, out var arbSummary, out string? arbError)
                    && arbSummary != null)
                {
                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = AuxiliaryFormatKind.LocalizationTable,
                        FormatId = LocalizationArbFormatId,
                        DisplayName = arbSummary.FormatName,
                        Localization = arbSummary,
                        Metadata = BuildLocalizationMetadata(arbSummary),
                        Diagnostics = arbSummary.Diagnostics
                    };
                }

                return PreserveUnknownBinary(
                    rawBytes,
                    fileName,
                    arbError ?? "Failed to validate ARB localization catalog; raw payload preserved intact.");
            }

            if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) || ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase))
            {
                char delim = ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
                if (LocalizationTableParser.TryParseDelimitedTable(rawBytes, delim, limits, fileName, out var tableSummary, out string? tableError)
                    && tableSummary != null)
                {
                    return new AuxiliaryInspectionResult
                    {
                        FormatKind = AuxiliaryFormatKind.LocalizationTable,
                        FormatId = delim == '\t' ? LocalizationTsvFormatId : LocalizationCsvFormatId,
                        DisplayName = tableSummary.FormatName,
                        Localization = tableSummary,
                        Metadata = BuildLocalizationMetadata(tableSummary),
                        Diagnostics = tableSummary.Diagnostics
                    };
                }

                return PreserveUnknownBinary(
                    rawBytes,
                    fileName,
                    tableError ?? "Delimited table validation failed; raw payload preserved intact.");
            }

            // 5. Safe non-destructive fallback: never discard unknown files.
            string fallbackReason = lowerName.EndsWith(".json", StringComparison.Ordinal)
                ? "JSON file did not match a supported 2D or localization schema; preserved raw payload intact."
                : "Unrecognized auxiliary format; preserved raw payload intact with SHA-256 and hex preview.";
            return PreserveUnknownBinary(rawBytes, fileName, fallbackReason);
        }

        internal static AuxiliaryInspectionResult PreserveUnknownBinary(
            byte[] rawBytes,
            string fileName,
            string reason,
            string? detectedMagic = null)
        {
            var diagnostics = new[]
            {
                new ExternalDiagnostic(
                    "AUX_UNKNOWN_BINARY_PRESERVED",
                    ExternalDiagnosticSeverity.Info,
                    reason,
                    fileName)
            };

            var preservation = BinarySafetyClassifier.CreatePreservationResult(
                rawBytes,
                fileName,
                reason,
                detectedMagic,
                diagnostics);

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["auxiliaryFormatKind"] = AuxiliaryFormatKind.UnknownBinary.ToString(),
                ["binaryPreserved"] = "true",
                ["sha256"] = preservation.Sha256Hex,
                ["sizeBytes"] = preservation.SizeBytes.ToString(CultureInfo.InvariantCulture),
                ["hexPreview"] = preservation.HexPreview,
                ["preservationReason"] = reason
            };

            if (!string.IsNullOrWhiteSpace(preservation.DetectedMagic))
            {
                metadata["detectedMagic"] = preservation.DetectedMagic;
            }

            return new AuxiliaryInspectionResult
            {
                FormatKind = AuxiliaryFormatKind.UnknownBinary,
                FormatId = UnknownBinaryFormatId,
                DisplayName = "Unknown Binary (Preserved)",
                BinaryPreservation = preservation,
                Metadata = metadata,
                Diagnostics = diagnostics
            };
        }

        internal static IReadOnlyDictionary<string, string> BuildLocalizationMetadata(LocalizationTableSummary summary)
        {
            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["auxiliaryFormatKind"] = AuxiliaryFormatKind.LocalizationTable.ToString(),
                ["formatName"] = summary.FormatName,
                ["entryCount"] = summary.EntryCount.ToString(CultureInfo.InvariantCulture),
                ["binaryPreserved"] = "false"
            };

            if (!string.IsNullOrWhiteSpace(summary.Locale))
            {
                meta["locale"] = summary.Locale;
            }

            if (summary.Columns.Count > 0)
            {
                meta["columns"] = string.Join(",", summary.Columns);
            }

            foreach (var kv in summary.Metadata)
            {
                meta.TryAdd(kv.Key, kv.Value);
            }

            return meta;
        }

        internal static IReadOnlyDictionary<string, string> BuildFormat2DMetadata(Format2DAssetSummary summary)
        {
            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["auxiliaryFormatKind"] = summary.FormatKind.ToString(),
                ["formatName"] = summary.FormatName,
                ["boneCount"] = summary.BoneCount.ToString(CultureInfo.InvariantCulture),
                ["slotCount"] = summary.SlotCount.ToString(CultureInfo.InvariantCulture),
                ["animationCount"] = summary.AnimationCount.ToString(CultureInfo.InvariantCulture),
                ["skinCount"] = summary.SkinCount.ToString(CultureInfo.InvariantCulture),
                ["textureCount"] = summary.TextureReferences.Count.ToString(CultureInfo.InvariantCulture),
                ["binaryPreserved"] = summary.BinaryPreservation?.RawBytesPreserved == true ? "true" : "false"
            };

            if (!string.IsNullOrWhiteSpace(summary.RuntimeVersion))
            {
                meta["runtimeVersion"] = summary.RuntimeVersion;
            }

            if (summary.TextureReferences.Count > 0)
            {
                meta["textureReferences"] = string.Join(";", summary.TextureReferences);
            }

            if (summary.CompanionReferences.Count > 0)
            {
                meta["companionReferences"] = string.Join(";", summary.CompanionReferences);
            }

            if (summary.BinaryPreservation != null)
            {
                meta["sha256"] = summary.BinaryPreservation.Sha256Hex;
                meta["hexPreview"] = summary.BinaryPreservation.HexPreview;
                if (!string.IsNullOrWhiteSpace(summary.BinaryPreservation.DetectedMagic))
                {
                    meta["detectedMagic"] = summary.BinaryPreservation.DetectedMagic;
                }
            }

            foreach (var kv in summary.Metadata)
            {
                meta.TryAdd(kv.Key, kv.Value);
            }

            return meta;
        }
    }

    internal sealed class AuxiliaryResourceDetector : IExternalResourceDetector
    {
        private static readonly string[] Extensions =
        {
            ".mo", ".po", ".arb", ".csv", ".tsv", ".json", ".skel", ".moc3"
        };

        public IReadOnlyCollection<string> SupportedExtensions => Extensions;

        public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
        {
            ArgumentNullException.ThrowIfNull(input);

            string ext = string.IsNullOrEmpty(input.Extension)
                ? ExternalDiscoveryInput.NormalizeExtension(input.FilePath)
                : ExternalDiscoveryInput.NormalizeExtension(input.Extension);
            string fileName = input.FileName;
            string lowerName = fileName.ToLowerInvariant();
            ReadOnlySpan<byte> header = input.HeaderSignatureBytes.Span;

            // Never steal files with specialized audio or video container signatures.
            if (BinarySafetyClassifier.IsSpecializedAudioOrVideoMagic(header))
            {
                return ExternalDetectionResult.NoMatch(AuxiliaryDataModule.DefaultModuleId);
            }

            // 1. Binary signature matches (MO, MOC3, Spine binary)
            if (LocalizationTableParser.IsGettextMoHeader(header, out bool isBigEndian))
            {
                bool extMatch = ext.Equals(".mo", StringComparison.OrdinalIgnoreCase);
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = AuxiliaryDataModule.LocalizationMoFormatId,
                    DisplayName = "GNU Gettext MO Catalog",
                    Kind = ExternalResourceKind.Container,
                    Confidence = extMatch ? 0.99 : 0.94,
                    MatchedBySignature = true,
                    MatchedByExtension = extMatch,
                    Evidence = extMatch
                        ? new[] { isBigEndian ? "Signature: MO-BE" : "Signature: MO-LE", "Extension: .mo" }
                        : new[] { isBigEndian ? "Signature: MO-BE" : "Signature: MO-LE" }
                };
            }

            if (Format2DInspector.IsMoc3Header(header))
            {
                bool extMatch = ext.Equals(".moc3", StringComparison.OrdinalIgnoreCase);
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = AuxiliaryDataModule.Live2DMoc3FormatId,
                    DisplayName = "Live2D Cubism MOC3",
                    Kind = ExternalResourceKind.Container,
                    Confidence = extMatch ? 0.99 : 0.94,
                    MatchedBySignature = true,
                    MatchedByExtension = extMatch,
                    Evidence = extMatch
                        ? new[] { "Signature: MOC3", "Extension: .moc3" }
                        : new[] { "Signature: MOC3" }
                };
            }

            if (ext.Equals(".skel", StringComparison.OrdinalIgnoreCase))
            {
                bool spineHeader = Format2DInspector.TryProbeSpineBinaryHeader(
                    header, out string? version, out _, out _, out _, out _, out _, out _);
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = AuxiliaryDataModule.SpineBinaryFormatId,
                    DisplayName = "Spine 2D Binary (.skel)",
                    Kind = ExternalResourceKind.Container,
                    Confidence = spineHeader ? 0.96 : 0.72,
                    MatchedBySignature = spineHeader,
                    MatchedByExtension = true,
                    Evidence = spineHeader
                        ? new[] { $"Signature: Spine {version}", "Extension: .skel" }
                        : new[] { "Extension: .skel" }
                };
            }

            if (ext.Equals(".mo", StringComparison.OrdinalIgnoreCase) || ext.Equals(".moc3", StringComparison.OrdinalIgnoreCase))
            {
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = AuxiliaryDataModule.UnknownBinaryFormatId,
                    DisplayName = "Unknown Binary (Preserved)",
                    Kind = ExternalResourceKind.Other,
                    Confidence = 0.55,
                    MatchedBySignature = false,
                    MatchedByExtension = true,
                    Evidence = new[] { $"Extension: {ext}", "BinaryPreserved" },
                    Diagnostic = $"Expected binary signature was not found for '{ext}'; raw bytes will be preserved intact."
                };
            }

            // 2. Check UTF-8 text safety on header probe (trimming incomplete trailing UTF-8 sequence when truncated).
            bool isTruncated = input.FileSizeBytes > header.Length;
            ReadOnlySpan<byte> probeSpan = TrimIncompleteTrailingUtf8(header, isTruncated);
            bool headerIsSafeUtf8 = BinarySafetyClassifier.IsSafeUtf8Text(probeSpan, out string? binaryReason);

            bool isTextAuxExt = ext is ".po" or ".arb" or ".csv" or ".tsv" or ".json";

            if (!headerIsSafeUtf8)
            {
                // Binary file masquerading under a text/unknown extension: preserve as UnknownBinary!
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = AuxiliaryDataModule.UnknownBinaryFormatId,
                    DisplayName = "Unknown Binary (Preserved)",
                    Kind = ExternalResourceKind.Other,
                    Confidence = isTextAuxExt ? 0.50 : 0.40,
                    MatchedBySignature = false,
                    MatchedByExtension = isTextAuxExt,
                    Evidence = new[] { "NonUtf8BinaryPayload", "PreservedRawBytes" },
                    Diagnostic = $"Binary bytes detected ({binaryReason}); preserved intact without text decoding."
                };
            }

            // 3. Text-based auxiliary formats
            if (ext.Equals(".po", StringComparison.OrdinalIgnoreCase))
            {
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = AuxiliaryDataModule.LocalizationPoFormatId,
                    DisplayName = "Gettext PO Catalog",
                    Kind = ExternalResourceKind.Other,
                    Confidence = 0.90,
                    MatchedBySignature = false,
                    MatchedByExtension = true,
                    Evidence = new[] { "Extension: .po", "ValidUtf8Header" }
                };
            }

            if (ext.Equals(".arb", StringComparison.OrdinalIgnoreCase))
            {
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = AuxiliaryDataModule.LocalizationArbFormatId,
                    DisplayName = "ARB Localization Catalog",
                    Kind = ExternalResourceKind.Other,
                    Confidence = 0.92,
                    MatchedBySignature = false,
                    MatchedByExtension = true,
                    Evidence = new[] { "Extension: .arb", "ValidUtf8Header" }
                };
            }

            if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) || ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase))
            {
                bool isTsv = ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase);
                return new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = AuxiliaryDataModule.DefaultModuleId,
                    FormatId = isTsv ? AuxiliaryDataModule.LocalizationTsvFormatId : AuxiliaryDataModule.LocalizationCsvFormatId,
                    DisplayName = isTsv ? "TSV Localization Table" : "CSV Localization Table",
                    Kind = ExternalResourceKind.Other,
                    Confidence = 0.80,
                    MatchedBySignature = false,
                    MatchedByExtension = true,
                    Evidence = new[] { $"Extension: {ext}", "ValidUtf8Header" }
                };
            }

            if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                if (lowerName.EndsWith(".model3.json", StringComparison.Ordinal))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = AuxiliaryDataModule.DefaultModuleId,
                        FormatId = AuxiliaryDataModule.Live2DModel3FormatId,
                        DisplayName = "Live2D Cubism Model3",
                        Kind = ExternalResourceKind.Container,
                        Confidence = 0.95,
                        MatchedBySignature = false,
                        MatchedByExtension = true,
                        Evidence = new[] { "Suffix: .model3.json", "ValidUtf8Header" }
                    };
                }

                if (lowerName.EndsWith(".skel.json", StringComparison.Ordinal))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = AuxiliaryDataModule.DefaultModuleId,
                        FormatId = AuxiliaryDataModule.SpineJsonFormatId,
                        DisplayName = "Spine 2D JSON",
                        Kind = ExternalResourceKind.Container,
                        Confidence = 0.95,
                        MatchedBySignature = false,
                        MatchedByExtension = true,
                        Evidence = new[] { "Suffix: .skel.json", "ValidUtf8Header" }
                    };
                }

                if (lowerName.EndsWith("_ske.json", StringComparison.Ordinal) || lowerName.EndsWith("_tex.json", StringComparison.Ordinal))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = AuxiliaryDataModule.DefaultModuleId,
                        FormatId = AuxiliaryDataModule.DragonBonesFormatId,
                        DisplayName = "DragonBones JSON",
                        Kind = ExternalResourceKind.Container,
                        Confidence = 0.94,
                        MatchedBySignature = false,
                        MatchedByExtension = true,
                        Evidence = new[] { "Suffix: DragonBones JSON", "ValidUtf8Header" }
                    };
                }

                string headerText = probeSpan.IsEmpty ? string.Empty : BinarySafetyClassifier.DecodeStrictUtf8(probeSpan);

                if (headerText.Contains("\"skeleton\"", StringComparison.Ordinal))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = AuxiliaryDataModule.DefaultModuleId,
                        FormatId = AuxiliaryDataModule.SpineJsonFormatId,
                        DisplayName = "Spine 2D JSON",
                        Kind = ExternalResourceKind.Container,
                        Confidence = 0.88,
                        MatchedBySignature = true,
                        MatchedByExtension = true,
                        Evidence = new[] { "HeaderKey: skeleton", "Extension: .json" }
                    };
                }

                if (headerText.Contains("\"FileReferences\"", StringComparison.Ordinal))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = AuxiliaryDataModule.DefaultModuleId,
                        FormatId = AuxiliaryDataModule.Live2DModel3FormatId,
                        DisplayName = "Live2D Cubism Model3",
                        Kind = ExternalResourceKind.Container,
                        Confidence = 0.88,
                        MatchedBySignature = true,
                        MatchedByExtension = true,
                        Evidence = new[] { "HeaderKey: FileReferences", "Extension: .json" }
                    };
                }

                if (headerText.Contains("\"armature\"", StringComparison.Ordinal) || headerText.Contains("\"SubTexture\"", StringComparison.Ordinal))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = AuxiliaryDataModule.DefaultModuleId,
                        FormatId = AuxiliaryDataModule.DragonBonesFormatId,
                        DisplayName = "DragonBones JSON",
                        Kind = ExternalResourceKind.Container,
                        Confidence = 0.88,
                        MatchedBySignature = true,
                        MatchedByExtension = true,
                        Evidence = new[] { "HeaderKey: DragonBones", "Extension: .json" }
                    };
                }

                if (headerText.Contains("\"@@locale\"", StringComparison.Ordinal)
                    || lowerName.StartsWith("strings_", StringComparison.Ordinal)
                    || lowerName.EndsWith("_loc.json", StringComparison.Ordinal)
                    || lowerName.Contains("localization", StringComparison.Ordinal))
                {
                    return new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = AuxiliaryDataModule.DefaultModuleId,
                        FormatId = AuxiliaryDataModule.LocalizationJsonFormatId,
                        DisplayName = "JSON Localization Table",
                        Kind = ExternalResourceKind.Other,
                        Confidence = 0.85,
                        MatchedBySignature = headerText.Contains("\"@@locale\"", StringComparison.Ordinal),
                        MatchedByExtension = true,
                        Evidence = new[] { "LocalizationJsonPattern", "Extension: .json" }
                    };
                }
            }

            return ExternalDetectionResult.NoMatch(AuxiliaryDataModule.DefaultModuleId);
        }

        private static ReadOnlySpan<byte> TrimIncompleteTrailingUtf8(ReadOnlySpan<byte> span, bool isTruncated)
        {
            if (!isTruncated || span.IsEmpty)
            {
                return span;
            }

            int end = span.Length;
            int back = 0;
            while (end > 0 && back < 4 && (span[end - 1] & 0xC0) == 0x80)
            {
                end--;
                back++;
            }

            if (end > 0 && (span[end - 1] & 0x80) != 0)
            {
                byte lead = span[end - 1];
                int expectedLen = lead switch
                {
                    >= 0xF0 => 4,
                    >= 0xE0 => 3,
                    >= 0xC0 => 2,
                    _ => 1
                };
                int actualLen = span.Length - (end - 1);
                if (actualLen < expectedLen)
                {
                    return span.Slice(0, end - 1);
                }
            }

            return span;
        }
    }

    internal sealed class AuxiliaryContainerReader : IExternalContainerReader
    {
        public ExternalContainerReadResult ReadContainer(
            ExternalDiscoveryInput input,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            limits ??= ExternalResourceLimits.Default;
            cancellationToken.ThrowIfCancellationRequested();

            limits.EnsureWithinSizeLimit(input.FileSizeBytes, input.FileName);

            byte[] rawBytes;
            if (!string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath))
            {
                var info = new FileInfo(input.FilePath);
                limits.EnsureWithinSizeLimit(info.Length, input.FileName);
                rawBytes = File.ReadAllBytes(input.FilePath);
            }
            else
            {
                rawBytes = input.HeaderSignatureBytes.ToArray();
            }

            cancellationToken.ThrowIfCancellationRequested();

            var inspection = AuxiliaryDataModule.InspectBytes(rawBytes, input.FileName, limits);

            var companionPaths = new List<string>();
            if (inspection.Format2D != null)
            {
                companionPaths.AddRange(inspection.Format2D.TextureReferences);
                companionPaths.AddRange(inspection.Format2D.CompanionReferences);
            }

            var descriptor = new ExternalResourceDescriptor
            {
                ResourceId = input.RelativePath ?? input.FilePath,
                ModuleId = AuxiliaryDataModule.DefaultModuleId,
                FormatId = inspection.FormatId,
                DisplayName = string.IsNullOrWhiteSpace(input.FileName) ? inspection.DisplayName : input.FileName,
                Kind = inspection.FormatKind is AuxiliaryFormatKind.Spine2D or AuxiliaryFormatKind.Live2DModel3 or AuxiliaryFormatKind.DragonBones
                    ? ExternalResourceKind.Container
                    : ExternalResourceKind.Other,
                FilePath = input.FilePath,
                RelativePath = input.RelativePath,
                FileSizeBytes = rawBytes.Length,
                DetectionConfidence = inspection.FormatKind == AuxiliaryFormatKind.UnknownBinary ? 0.50 : 0.95,
                CompanionPaths = companionPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Metadata = inspection.Metadata,
                Diagnostics = inspection.Diagnostics
            };

            return new ExternalContainerReadResult
            {
                Success = true,
                Resource = descriptor,
                Diagnostics = inspection.Diagnostics
            };
        }
    }

    internal sealed class AuxiliaryResourceExporter : IExternalResourceExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public ExternalExportResult Export(
            ExternalDiscoveryInput input,
            ExternalResourceDescriptor descriptor,
            string outputDirectory,
            ExternalExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(descriptor);

            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return new ExternalExportResult
                {
                    Success = false,
                    ErrorMessage = "Output directory cannot be empty."
                };
            }

            options ??= new ExternalExportOptions();
            var limits = options.Limits ?? ExternalResourceLimits.Default;
            cancellationToken.ThrowIfCancellationRequested();

            string fullRoot = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullRoot);

            byte[] rawBytes;
            if (!string.IsNullOrWhiteSpace(input.FilePath) && File.Exists(input.FilePath))
            {
                var info = new FileInfo(input.FilePath);
                limits.EnsureWithinSizeLimit(info.Length, input.FileName);
                rawBytes = File.ReadAllBytes(input.FilePath);
            }
            else
            {
                rawBytes = input.HeaderSignatureBytes.ToArray();
            }

            string fileName = !string.IsNullOrWhiteSpace(input.FileName)
                ? input.FileName
                : Path.GetFileName(descriptor.FilePath);
            var inspection = AuxiliaryDataModule.InspectBytes(rawBytes, fileName, limits);

            var reservedPaths = SafePathValidator.CreateReservedPathSet();
            var exportedEntries = new List<ExternalExportedStreamEntry>();
            var diagnostics = new List<ExternalDiagnostic>(inspection.Diagnostics);

            string baseStem = !string.IsNullOrWhiteSpace(fileName)
                ? Path.GetFileNameWithoutExtension(fileName)
                : (!string.IsNullOrWhiteSpace(descriptor.DisplayName) ? descriptor.DisplayName : "auxiliary_resource");
            if (string.IsNullOrWhiteSpace(baseStem))
            {
                baseStem = "auxiliary_resource";
            }

            string safeStem = DefaultExternalResourceExporter.SanitizeFileNameSegment(baseStem);

            // Preserve raw binary intact on disk whenever binary preservation is active.
            if (inspection.BinaryPreservation != null && inspection.BinaryPreservation.RawBytesPreserved)
            {
                string origExt = ExternalDiscoveryInput.NormalizeExtension(fileName);
                string preservedName = string.IsNullOrEmpty(origExt)
                    ? safeStem + ".preserved.bin"
                    : safeStem + ".preserved" + origExt;

                string preservedPath = options.OverwriteExisting
                    ? SafePathValidator.ResolveSafeOutputPath(fullRoot, preservedName)
                    : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, preservedName, reservedPaths, checkExistingOnDisk: true);

                File.WriteAllBytes(preservedPath, inspection.BinaryPreservation.RawBytes.ToArray());

                exportedEntries.Add(new ExternalExportedStreamEntry
                {
                    StreamId = "preserved-raw-binary",
                    StreamName = fileName,
                    Codec = "raw-binary-preserved",
                    Exported = true,
                    OutputPath = preservedPath,
                    OutputSizeBytes = inspection.BinaryPreservation.SizeBytes
                });
            }

            string? metadataSidecarPath = null;
            if (options.WriteMetadataSidecar)
            {
                string sidecarName = safeStem + ".metadata.json";
                metadataSidecarPath = options.OverwriteExisting
                    ? SafePathValidator.ResolveSafeOutputPath(fullRoot, sidecarName)
                    : SafePathValidator.ReserveUniqueSafeOutputPath(fullRoot, sidecarName, reservedPaths, checkExistingOnDisk: true);

                var payload = new
                {
                    schemaVersion = 1,
                    resource = descriptor,
                    inspection,
                    exportedEntries,
                    diagnostics
                };

                string json = JsonSerializer.Serialize(payload, JsonOptions)
                    .Replace("\r\n", "\n")
                    .Replace("\r", "\n");
                File.WriteAllText(metadataSidecarPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return new ExternalExportResult
            {
                Success = true,
                OutputDirectory = fullRoot,
                MetadataSidecarPath = metadataSidecarPath,
                Streams = exportedEntries,
                Diagnostics = diagnostics
            };
        }
    }
}
