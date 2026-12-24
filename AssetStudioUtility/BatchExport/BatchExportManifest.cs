#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio.BatchExport
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BatchEntryStatus
    {
        Exported,
        ResumedSkipped,
        Skipped,
        Failed,
        Planned
    }

    public sealed class BatchFormatLoss
    {
        public string Code { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public ExportDiagnosticSeverity Severity { get; init; } = ExportDiagnosticSeverity.Warning;
    }

    public sealed class BatchCompanionArtifact
    {
        public string RelativePath { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public string Sha256 { get; init; } = string.Empty;
        public long ByteSize { get; init; }
    }

    public sealed class BatchModelValidationInfo
    {
        public string Format { get; init; } = string.Empty;
        public bool IsValid { get; init; }
        public int ErrorCount { get; init; }
        public int WarningCount { get; init; }
        public int MeshCount { get; init; }
        public int TriangleCount { get; init; }
        public int MaterialCount { get; init; }
        public int TextureCount { get; init; }
        public int MaxUvChannels { get; init; }
        public int SkinCount { get; init; }
        public int AnimationCount { get; init; }
        public List<string> Errors { get; init; } = new();
        public List<string> Warnings { get; init; } = new();
    }

    public sealed class BatchExportManifestEntry
    {
        public string SourceKey { get; init; } = string.Empty;
        public string SerializedFileName { get; init; } = string.Empty;
        public string OriginalPath { get; init; } = string.Empty;
        public long PathId { get; init; }
        public int? SliceIndex { get; init; }
        public string AssetType { get; init; } = string.Empty;
        public string AssetName { get; init; } = string.Empty;
        public string Container { get; init; } = string.Empty;
        public string UnityVersion { get; init; } = string.Empty;
        public long SourceByteSize { get; init; }
        public string SourceSha256 { get; init; } = string.Empty;
        public string OutputRelativePath { get; init; } = string.Empty;
        public BatchEntryStatus Status { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        [JsonIgnore]
        public string OutputSha256 => Sha256;
        public long OutputByteSize { get; init; }
        public List<string> AppliedConversions { get; init; } = new();
        public List<BatchFormatLoss> FormatLosses { get; init; } = new();
        public BatchModelValidationInfo? ModelValidation { get; init; }
        public List<BatchCompanionArtifact>? CompanionArtifacts { get; init; }
        public string? CollisionResolvedFrom { get; init; }
        public string? FailureCode { get; init; }
        public string? FailureMessage { get; init; }
    }

    public sealed class BatchExportManifestSummary
    {
        public int TotalMatched { get; init; }
        public int ExportedCount { get; init; }
        public int ResumedSkippedCount { get; init; }
        public int SkippedCount { get; init; }
        public int FailedCount { get; init; }
        public int PlannedCount { get; init; }
        public int CollisionCount { get; init; }
        public int FormatLossCount { get; init; }
        public int ModelsValidatedCount { get; init; }
        public int ModelsValidCount { get; init; }
        public int ModelsInvalidCount { get; init; }
        public int CompanionArtifactCount { get; init; }
        public int CheckpointCount { get; init; }
    }

    /// <summary>
    /// Deterministic JSON manifest recording every asset processed in a batch export run,
    /// including source identity, source and output SHA-256 checksums, output path, applied conversions,
    /// post-export model validation results, companion artifacts, explicit format-limitation losses,
    /// and failures for safe resumability without duplication.
    /// </summary>
    public sealed class BatchExportManifest
    {
        public const int CurrentSchemaVersion = 1;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string PresetName { get; init; } = string.Empty;
        public int PresetSchemaVersion { get; init; } = ExportPreset.CurrentSchemaVersion;
        public string OptionsFingerprint { get; init; } = string.Empty;
        public string ExporterVersion { get; init; } = string.Empty;
        public string CommitHash { get; init; } = string.Empty;
        public string BuildChannel { get; init; } = string.Empty;
        public string InputPath { get; init; } = string.Empty;
        public string OutputDirectory { get; init; } = string.Empty;
        public bool DryRun { get; init; }
        public ExportOutcomeStatus OutcomeStatus { get; init; } = ExportOutcomeStatus.Completed;
        public string CreatedUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        public string UpdatedUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        public BatchExportManifestSummary Summary { get; init; } = new();
        public List<BatchExportManifestEntry> Entries { get; init; } = new();

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static BatchExportManifest FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("Batch export manifest JSON is empty.");
            }

            BatchExportManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<BatchExportManifest>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Failed to parse batch export manifest JSON: {ex.Message}", ex);
            }

            if (manifest == null)
            {
                throw new InvalidDataException("Batch export manifest deserialized to null.");
            }

            if (manifest.SchemaVersion < 1 || manifest.SchemaVersion > CurrentSchemaVersion)
            {
                throw new InvalidDataException($"Unsupported batch export manifest schemaVersion '{manifest.SchemaVersion}'.");
            }

            return manifest;
        }

        public static BatchExportManifest? TryLoadFromFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            string fullPath = Path.GetFullPath(filePath);
            if (!File.Exists(fullPath))
            {
                if (BatchExportManifestJournal.TryReadHeader(fullPath, out int schemaVersion, out string optionsFingerprint))
                {
                    var recovered = new BatchExportManifest
                    {
                        SchemaVersion = schemaVersion,
                        OptionsFingerprint = optionsFingerprint
                    };
                    return BatchExportManifestJournal.TryReplayInto(fullPath, recovered) > 0
                        ? recovered
                        : null;
                }

                return null;
            }

            try
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
                var manifest = JsonSerializer.Deserialize<BatchExportManifest>(fs, JsonOptions);
                if (manifest == null || manifest.SchemaVersion < 1 || manifest.SchemaVersion > CurrentSchemaVersion)
                {
                    return null;
                }
                BatchExportManifestJournal.TryReplayInto(fullPath, manifest);
                return manifest;
            }
            catch
            {
                return null;
            }
        }

        public void WriteJson(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Manifest file path must not be empty.", nameof(filePath));
            }

            string fullPath = Path.GetFullPath(filePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = fullPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    JsonSerializer.Serialize(fs, this, JsonOptions);
                    fs.Flush();
                }

                File.Move(tmpPath, fullPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                }
                throw;
            }
        }

        public static string ComputeFileSha256(string filePath) => ComputeFileSha256(filePath, CancellationToken.None);

        internal static string ComputeFileSha256(string filePath, CancellationToken cancellationToken)
        {
            return Convert.ToHexStringLower(ExportFileIntegrity.Read(filePath, cancellationToken).Digest);
        }

        internal static string ComputeStreamSliceSha256(
            Stream stream,
            long offset,
            long length,
            byte[] reusableBuffer,
            CancellationToken cancellationToken)
        {
            if (length <= 0)
            {
                return Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty));
            }

            long savedPos = stream.Position;
            try
            {
                stream.Position = offset;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long remaining = length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(reusableBuffer.Length, remaining);
                    int read = stream.Read(reusableBuffer, 0, toRead);
                    if (read <= 0)
                    {
                        break;
                    }
                    hasher.AppendData(reusableBuffer, 0, read);
                    remaining -= read;
                }

                return Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            finally
            {
                stream.Position = savedPos;
            }
        }
    }
}
