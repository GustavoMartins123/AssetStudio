#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace AssetStudio.ExternalMiddleware
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExternalResourceKind
    {
        Unknown = 0,
        AudioBank = 1,
        AudioStream = 2,
        AudioCueSheet = 3,
        AudioArchive = 4,
        Container = 5,
        Other = 6
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExternalProtectionStatus
    {
        None = 0,
        Encrypted = 1,
        Obfuscated = 2,
        UnsupportedProtection = 3
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExternalDiagnosticSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2,
        Loss = 3
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExternalAssociationEvidenceKind
    {
        StreamingAssetsPath = 0,
        TextAssetReference = 1,
        MonoBehaviourField = 2,
        AssetBundlePath = 3,
        NamingConvention = 4,
        CompanionBankReference = 5,
        ProjectPathProximity = 6
    }

    [Flags]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExternalModuleCapability
    {
        None = 0,
        Detection = 1 << 0,
        ContainerInspection = 1 << 1,
        AudioDecoding = 1 << 2,
        AudioPreview = 1 << 3,
        AudioExport = 1 << 4,
        MetadataExport = 1 << 5,
        ProjectAssociation = 1 << 6
    }

    public sealed record ExternalDiagnostic(
        string Code,
        ExternalDiagnosticSeverity Severity,
        string Message,
        string? Context = null);

    public sealed record ExternalModuleLicenseInfo(
        string ModuleName,
        string LicenseSpdx,
        bool Redistributable,
        bool RequiresExternalSdk,
        string Notes,
        bool UsesNativeCode = false);

    public sealed class ExternalProjectContext
    {
        public string? ProjectRoot { get; init; }
        public bool IsUnderStreamingAssets { get; init; }
        public IReadOnlyList<string> SiblingFileNames { get; init; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, string> Tags { get; init; } = EmptyStringDictionary.Instance;
    }

    public sealed class ExternalDiscoveryInput
    {
        public const int DefaultHeaderProbeBytes = 64;

        public string FilePath { get; init; } = string.Empty;
        public string? RelativePath { get; init; }
        public string Extension { get; init; } = string.Empty;
        public long FileSizeBytes { get; init; }
        public ReadOnlyMemory<byte> HeaderSignatureBytes { get; init; } = ReadOnlyMemory<byte>.Empty;
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public ExternalProjectContext? ProjectContext { get; init; }

        public string FileName => string.IsNullOrEmpty(FilePath)
            ? string.Empty
            : Path.GetFileName(FilePath.Replace('\\', '/'));

        public static string NormalizeExtension(string? extensionOrPath)
        {
            if (string.IsNullOrWhiteSpace(extensionOrPath))
            {
                return string.Empty;
            }

            string ext = extensionOrPath.Contains('/') || extensionOrPath.Contains('\\')
                ? Path.GetExtension(extensionOrPath)
                : (extensionOrPath.StartsWith('.') ? extensionOrPath : Path.GetExtension(extensionOrPath));

            if (string.IsNullOrEmpty(ext) && !extensionOrPath.Contains('/') && !extensionOrPath.Contains('\\') && !extensionOrPath.StartsWith('.'))
            {
                ext = "." + extensionOrPath;
            }

            return ext.ToLowerInvariant();
        }

        public static ExternalDiscoveryInput FromFile(
            string filePath,
            string? projectRoot = null,
            int maxHeaderBytes = DefaultHeaderProbeBytes,
            IReadOnlyDictionary<string, string>? metadata = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path cannot be null or empty.", nameof(filePath));
            }

            if (maxHeaderBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxHeaderBytes), "Header probe size cannot be negative.");
            }

            string fullPath = Path.GetFullPath(filePath);
            var fileInfo = new FileInfo(fullPath);
            long size = fileInfo.Exists ? fileInfo.Length : 0L;
            byte[] header = Array.Empty<byte>();

            if (fileInfo.Exists && size > 0 && maxHeaderBytes > 0)
            {
                int toRead = (int)Math.Min(size, maxHeaderBytes);
                header = new byte[toRead];
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int readTotal = 0;
                while (readTotal < toRead)
                {
                    int n = fs.Read(header, readTotal, toRead - readTotal);
                    if (n <= 0)
                    {
                        break;
                    }
                    readTotal += n;
                }

                if (readTotal < toRead)
                {
                    Array.Resize(ref header, readTotal);
                }
            }

            string? relativePath = null;
            bool isUnderStreamingAssets = false;
            if (!string.IsNullOrWhiteSpace(projectRoot))
            {
                string fullRoot = Path.GetFullPath(projectRoot);
                if (SafePathValidator.IsPathWithinRoot(fullRoot, fullPath, allowEqualToRoot: false))
                {
                    relativePath = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
                    isUnderStreamingAssets = relativePath.Contains("StreamingAssets/", StringComparison.OrdinalIgnoreCase);
                }
            }
            else
            {
                isUnderStreamingAssets = fullPath.Replace('\\', '/')
                    .Contains("/StreamingAssets/", StringComparison.OrdinalIgnoreCase);
            }

            return new ExternalDiscoveryInput
            {
                FilePath = fullPath,
                RelativePath = relativePath,
                Extension = NormalizeExtension(fullPath),
                FileSizeBytes = size,
                HeaderSignatureBytes = header,
                Metadata = metadata ?? EmptyStringDictionary.Instance,
                ProjectContext = new ExternalProjectContext
                {
                    ProjectRoot = string.IsNullOrWhiteSpace(projectRoot) ? null : Path.GetFullPath(projectRoot),
                    IsUnderStreamingAssets = isUnderStreamingAssets
                }
            };
        }
    }

    public sealed class ExternalDetectionResult
    {
        public bool IsMatch { get; init; }
        public string ModuleId { get; init; } = string.Empty;
        public string FormatId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public ExternalResourceKind Kind { get; init; } = ExternalResourceKind.Unknown;
        public double Confidence { get; init; }
        public bool MatchedBySignature { get; init; }
        public bool MatchedByExtension { get; init; }
        public IReadOnlyList<string> Evidence { get; init; } = Array.Empty<string>();
        public string? Diagnostic { get; init; }

        public static ExternalDetectionResult NoMatch(string moduleId = "") => new()
        {
            IsMatch = false,
            ModuleId = moduleId,
            Confidence = 0.0
        };
    }

    public sealed class ExternalStreamDescriptor
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Codec { get; init; } = string.Empty;
        public int Channels { get; init; }
        public int SampleRate { get; init; }
        public int BitsPerSample { get; init; }
        public double DurationSeconds { get; init; }
        public long SampleCount { get; init; }
        public long? LoopStart { get; init; }
        public long? LoopEnd { get; init; }
        public bool IsLooping { get; init; }
        public bool IsEncrypted { get; init; }
        public bool IsDecodable { get; init; }
        public ExternalProtectionStatus ProtectionStatus { get; init; } = ExternalProtectionStatus.None;
        public long SizeBytes { get; init; }
        public long OffsetBytes { get; init; }
        public string? UnsupportedReason { get; init; }
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
    }

    public sealed class ExternalEventDescriptor
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? Path { get; init; }
        public IReadOnlyList<string> StreamIds { get; init; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
    }

    public sealed class ExternalProjectAssociation
    {
        public ExternalAssociationEvidenceKind EvidenceKind { get; init; }
        public double Confidence { get; init; }
        public bool IsExactMatch { get; init; }
        public string MatchTier { get; init; } = "name-heuristic";
        public string UnityAssetPath { get; init; } = string.Empty;
        public string UnityAssetName { get; init; } = string.Empty;
        public string UnityAssetType { get; init; } = string.Empty;
        public long? UnityPathId { get; init; }
        public string? SourceFile { get; init; }
        public string ExternalResourcePath { get; init; } = string.Empty;
        public IReadOnlyList<string> EvidenceDetails { get; init; } = Array.Empty<string>();
    }

    public sealed class ExternalResourceDescriptor
    {
        public string ResourceId { get; init; } = string.Empty;
        public string ModuleId { get; init; } = string.Empty;
        public string FormatId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public ExternalResourceKind Kind { get; init; } = ExternalResourceKind.Unknown;
        public string FilePath { get; init; } = string.Empty;
        public string? RelativePath { get; init; }
        public long FileSizeBytes { get; init; }
        public double DetectionConfidence { get; init; }
        public bool IsEncrypted { get; init; }
        public ExternalProtectionStatus ProtectionStatus { get; init; } = ExternalProtectionStatus.None;
        public IReadOnlyList<string> CompanionPaths { get; init; } = Array.Empty<string>();
        public IReadOnlyList<ExternalStreamDescriptor> Streams { get; init; } = Array.Empty<ExternalStreamDescriptor>();
        public IReadOnlyList<ExternalEventDescriptor> Events { get; init; } = Array.Empty<ExternalEventDescriptor>();
        public IReadOnlyList<ExternalProjectAssociation> Associations { get; init; } = Array.Empty<ExternalProjectAssociation>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class ExternalContainerReadResult
    {
        public bool Success { get; init; }
        public ExternalResourceDescriptor? Resource { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public string? ErrorMessage { get; init; }
    }

    public sealed class ExternalDecodeOptions
    {
        public ExternalResourceLimits? Limits { get; init; }
        public double? MaxDurationSeconds { get; init; }
        public ulong? DecryptionKey { get; init; }
        public ushort? DecryptionSubkey { get; init; }
        public string? FsbDecryptionKey { get; init; }
        public FmodFsbCipherMode? FsbCipherMode { get; init; }
        public ExternalMiddlewareKeyProfileSet? KeyProfiles { get; init; }
    }

    public sealed class ExternalDecodeResult
    {
        public bool Success { get; init; }
        public string StreamId { get; init; } = string.Empty;
        public byte[]? WavBytes { get; init; }
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public int BitsPerSample { get; init; }
        public double DurationSeconds { get; init; }
        public bool IsTruncated { get; init; }
        public bool IsProtectedOrEncrypted { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public string? ErrorMessage { get; init; }
    }

    public sealed class ExternalPreviewOptions
    {
        public const double DefaultMaxPreviewDurationSeconds = 15.0;
        public const int DefaultMaxPreviewBytes = 8 * 1024 * 1024;

        public double MaxDurationSeconds { get; init; } = DefaultMaxPreviewDurationSeconds;
        public int MaxPreviewBytes { get; init; } = DefaultMaxPreviewBytes;
        public ExternalResourceLimits? Limits { get; init; }
        public ulong? DecryptionKey { get; init; }
        public ushort? DecryptionSubkey { get; init; }
        public string? FsbDecryptionKey { get; init; }
        public FmodFsbCipherMode? FsbCipherMode { get; init; }
        public ExternalMiddlewareKeyProfileSet? KeyProfiles { get; init; }
    }

    public sealed class ExternalPreviewResult
    {
        public bool Success { get; init; }
        public string StreamId { get; init; } = string.Empty;
        public byte[]? WavBytes { get; init; }
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public int BitsPerSample { get; init; }
        public double PreviewDurationSeconds { get; init; }
        public double OriginalDurationSeconds { get; init; }
        public bool IsTruncated { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public string? ErrorMessage { get; init; }
    }

    public sealed class ExternalExportOptions
    {
        public bool WriteMetadataSidecar { get; init; } = true;
        public bool InjectWavSmplLoopChunk { get; init; } = true;
        public bool OverwriteExisting { get; init; } = false;
        public bool DecodeAudioToWav { get; init; } = false;
        public bool DecodeVideoAudioToWav { get; init; } = false;
        public ulong? DecryptionKey { get; init; }
        public ushort? DecryptionSubkey { get; init; }
        public string? FsbDecryptionKey { get; init; }
        public FmodFsbCipherMode? FsbCipherMode { get; init; }
        public ExternalMiddlewareKeyProfileSet? KeyProfiles { get; init; }
        public ExternalResourceLimits? Limits { get; init; }
    }

    public sealed class ExternalExportedStreamEntry
    {
        public string StreamId { get; init; } = string.Empty;
        public string StreamName { get; init; } = string.Empty;
        public string Codec { get; init; } = string.Empty;
        public bool Exported { get; init; }
        public string? OutputPath { get; init; }
        public bool LoopChunkWritten { get; init; }
        public long OutputSizeBytes { get; init; }
        public string? SkippedReason { get; init; }
    }

    public sealed class ExternalExportResult
    {
        public bool Success { get; init; }
        public string OutputDirectory { get; init; } = string.Empty;
        public string? MetadataSidecarPath { get; init; }
        public IReadOnlyList<ExternalExportedStreamEntry> Streams { get; init; } = Array.Empty<ExternalExportedStreamEntry>();
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
        public string? ErrorMessage { get; init; }
    }

    internal static class EmptyStringDictionary
    {
        public static readonly IReadOnlyDictionary<string, string> Instance =
            new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase);
    }
}
