#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio.SceneExport.Recovery;

/// <summary>
/// Formal classification of each asset in a Unity project recovery manifest.
/// </summary>
public enum RecoveryAssetStatus
{
    Exported = 0,
    Converted = 1,
    Omitted = 2,
    Placeholder = 3
}

/// <summary>
/// Classifies why an asset was emitted as a placeholder or degraded substitute.
/// </summary>
public enum RecoveryPlaceholderKind
{
    None = 0,
    MissingScriptStub = 1,
    FallbackMaterial = 2,
    UnsupportedShader = 3,
    MissingTexture = 4,
    UnsupportedAssetType = 5,
    TruncatedPayload = 6
}

/// <summary>
/// Single deterministic asset record inside a project recovery manifest.
/// </summary>
public sealed record RecoveryManifestEntry(
    string AssetName,
    string OriginalType,
    string SourceFile,
    long PathId,
    string DeterministicGuid,
    string OutputRelativePath,
    RecoveryAssetStatus Status,
    RecoveryPlaceholderKind PlaceholderKind,
    string Reason,
    bool HasPreview,
    string Sha256);

/// <summary>
/// Aggregate recovery fidelity summary suitable for GUI/CLI preview before or after export.
/// </summary>
public sealed record RecoveryPreviewSummary(
    int TotalAssets,
    int ExportedCount,
    int ConvertedCount,
    int OmittedCount,
    int PlaceholderCount,
    double FidelityScorePercent,
    IReadOnlyDictionary<RecoveryPlaceholderKind, int> PlaceholderBreakdownByKind,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Versioned, deterministic Unity project recovery manifest document.
/// </summary>
public sealed record ProjectRecoveryManifestDocument(
    int SchemaVersion,
    string UnityVersion,
    RecoveryPreviewSummary Summary,
    IReadOnlyList<RecoveryManifestEntry> Entries)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Creates a deterministically sorted recovery manifest and computes its fidelity summary.
    /// </summary>
    public static ProjectRecoveryManifestDocument Create(
        string? unityVersion,
        IEnumerable<RecoveryManifestEntry>? entries,
        IEnumerable<string>? additionalDiagnostics = null)
    {
        string normalizedUnityVersion = string.IsNullOrWhiteSpace(unityVersion) ? "unknown" : unityVersion.Trim();

        var sortedEntries = (entries ?? Array.Empty<RecoveryManifestEntry>())
            .Where(e => e != null)
            .OrderBy(e => e.OutputRelativePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(e => e.SourceFile ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(e => e.PathId)
            .ThenBy(e => e.AssetName ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(e => e.OriginalType ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        int exported = 0;
        int converted = 0;
        int omitted = 0;
        int placeholder = 0;

        var breakdown = new SortedDictionary<RecoveryPlaceholderKind, int>();
        var diagnostics = new List<string>();

        foreach (var entry in sortedEntries)
        {
            switch (entry.Status)
            {
                case RecoveryAssetStatus.Exported:
                    exported++;
                    break;
                case RecoveryAssetStatus.Converted:
                    converted++;
                    break;
                case RecoveryAssetStatus.Omitted:
                    omitted++;
                    break;
                case RecoveryAssetStatus.Placeholder:
                    placeholder++;
                    if (entry.PlaceholderKind != RecoveryPlaceholderKind.None)
                    {
                        breakdown.TryGetValue(entry.PlaceholderKind, out int count);
                        breakdown[entry.PlaceholderKind] = count + 1;
                    }
                    else
                    {
                        diagnostics.Add($"Placeholder entry '{entry.AssetName}' (PathID {entry.PathId}) has PlaceholderKind.None.");
                    }
                    break;
            }
        }

        if (additionalDiagnostics != null)
        {
            foreach (string diag in additionalDiagnostics)
            {
                if (!string.IsNullOrWhiteSpace(diag))
                {
                    diagnostics.Add(diag.Trim());
                }
            }
        }

        int total = sortedEntries.Count;
        double fidelityScore = ComputeFidelityScorePercent(total, exported, converted, placeholder);

        var summary = new RecoveryPreviewSummary(
            TotalAssets: total,
            ExportedCount: exported,
            ConvertedCount: converted,
            OmittedCount: omitted,
            PlaceholderCount: placeholder,
            FidelityScorePercent: fidelityScore,
            PlaceholderBreakdownByKind: breakdown,
            Diagnostics: diagnostics);

        return new ProjectRecoveryManifestDocument(
            SchemaVersion: CurrentSchemaVersion,
            UnityVersion: normalizedUnityVersion,
            Summary: summary,
            Entries: sortedEntries);
    }

    /// <summary>
    /// Computes weighted recovery fidelity percentage (0..100, rounded to 2 decimal places).
    /// Exported = 1.0, Converted = 0.85, Placeholder = 0.25, Omitted = 0.0.
    /// </summary>
    public static double ComputeFidelityScorePercent(int total, int exported, int converted, int placeholder)
    {
        if (total <= 0)
        {
            return 100.0;
        }

        double weighted = (exported * 1.0) + (converted * 0.85) + (placeholder * 0.25);
        double percent = Math.Clamp((weighted / total) * 100.0, 0.0, 100.0);
        return Math.Round(percent, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Serializes this manifest to deterministic, indented UTF-8 JSON with LF newlines.
    /// </summary>
    public string ToDeterministicJson()
    {
        using var stream = new MemoryStream(1024);
        var writerOptions = new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n"
        };

        using (var writer = new Utf8JsonWriter(stream, writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("unityVersion", UnityVersion ?? string.Empty);

            writer.WritePropertyName("summary");
            writer.WriteStartObject();
            writer.WriteNumber("totalAssets", Summary.TotalAssets);
            writer.WriteNumber("exportedCount", Summary.ExportedCount);
            writer.WriteNumber("convertedCount", Summary.ConvertedCount);
            writer.WriteNumber("omittedCount", Summary.OmittedCount);
            writer.WriteNumber("placeholderCount", Summary.PlaceholderCount);
            writer.WriteNumber("fidelityScorePercent", Summary.FidelityScorePercent);

            writer.WritePropertyName("placeholderBreakdownByKind");
            writer.WriteStartObject();
            foreach (var kvp in Summary.PlaceholderBreakdownByKind.OrderBy(k => (int)k.Key))
            {
                writer.WriteNumber(kvp.Key.ToString(), kvp.Value);
            }
            writer.WriteEndObject();

            writer.WritePropertyName("diagnostics");
            writer.WriteStartArray();
            foreach (string diag in Summary.Diagnostics)
            {
                writer.WriteStringValue(diag);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WritePropertyName("entries");
            writer.WriteStartArray();
            foreach (var entry in Entries)
            {
                writer.WriteStartObject();
                writer.WriteString("assetName", entry.AssetName ?? string.Empty);
                writer.WriteString("originalType", entry.OriginalType ?? string.Empty);
                writer.WriteString("sourceFile", entry.SourceFile ?? string.Empty);
                writer.WriteNumber("pathId", entry.PathId);
                writer.WriteString("deterministicGuid", entry.DeterministicGuid ?? string.Empty);
                writer.WriteString("outputRelativePath", entry.OutputRelativePath ?? string.Empty);
                writer.WriteString("status", entry.Status.ToString());
                writer.WriteString("placeholderKind", entry.PlaceholderKind.ToString());
                writer.WriteString("reason", entry.Reason ?? string.Empty);
                writer.WriteBoolean("hasPreview", entry.HasPreview);
                writer.WriteString("sha256", entry.Sha256 ?? string.Empty);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }
}
