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
        public string OutputRelativePath { get; init; } = string.Empty;
        public BatchEntryStatus Status { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        public long OutputByteSize { get; init; }
        public List<string> AppliedConversions { get; init; } = new();
        public List<BatchFormatLoss> FormatLosses { get; init; } = new();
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
    }

    /// <summary>
    /// Deterministic JSON manifest recording every asset processed in a batch export run,
    /// including source identity, output path, applied conversions, explicit format-limitation
    /// losses, failures, and SHA-256 checksums for safe resumability.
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
                return null;
            }

            try
            {
                return FromJson(File.ReadAllText(fullPath, Encoding.UTF8));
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
                File.WriteAllText(tmpPath, ToJson(), Utf8NoBom);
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
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024);
            byte[] hash = cancellationToken.CanBeCanceled
                ? SHA256.HashDataAsync(stream, cancellationToken).AsTask().GetAwaiter().GetResult()
                : SHA256.HashData(stream);
            return Convert.ToHexStringLower(hash);
        }
    }
}
