#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AssetStudio.Extensions;

/// <summary>
/// Reference read-only <see cref="IExtensionAnalyzer"/> demonstrating how a third-party extension
/// plugs into <see cref="ExtensionRegistry"/> without modifying any core application files.
/// </summary>
public sealed class MetadataSummaryAnalyzerExtension : IExtensionAnalyzer
{
    public const string ExtensionId = "assetstudio.sample.metadata-analyzer";
    public const string FormatIdGeneric = "generic-asset";

    private static readonly ExtensionApiVersion ExtensionVersion = new(1, 0, 0);

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities =
        new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.Analyzer,
                FormatIds: new[] { FormatIdGeneric, "binary", "text" },
                SupportedExtensions: new[] { ".bin", ".dat", ".txt", ".json" },
                Priority: 10,
                ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true,
                Description: "Computes read-only payload size, SHA-256 digest, and zero-byte density findings.")
        };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "Sample Metadata Summary Analyzer";
    public ExtensionApiVersion Version => ExtensionVersion;
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public static ExtensionManifest CreateManifest(string? sha256 = null)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = ExtensionId,
            Name = "Sample Metadata Summary Analyzer",
            Version = ExtensionVersion.ToString(),
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "AssetStudioUtility.dll",
            EntryType = typeof(MetadataSummaryAnalyzerExtension).FullName ?? nameof(MetadataSummaryAnalyzerExtension),
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { FormatIdGeneric, "binary", "text" },
                    SupportedExtensions = new[] { ".bin", ".dat", ".txt", ".json" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true,
                    Description = "Computes read-only payload size, SHA-256 digest, and zero-byte density findings."
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Sha256 = sha256 ?? string.Empty,
            Publisher = "AssetStudio SDK Samples",
            LicenseSpdx = "MIT"
        };
    }

    public ValueTask InitializeAsync(ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public bool CanAnalyze(ExtensionAssetDescriptor asset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (asset is null || string.IsNullOrWhiteSpace(asset.FormatId))
        {
            return false;
        }

        string fmt = asset.FormatId.Trim();
        return fmt.Equals(FormatIdGeneric, StringComparison.OrdinalIgnoreCase)
            || fmt.Equals("binary", StringComparison.OrdinalIgnoreCase)
            || fmt.Equals("text", StringComparison.OrdinalIgnoreCase);
    }

    public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);

        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Cancelled());
        }

        if (asset is null || payload is null)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Failure("Asset descriptor and payload are required."));
        }

        if (!CanAnalyze(asset))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Unsupported($"Format '{asset.FormatId}' is not supported by {Id}."));
        }

        context.ReportProgress(0, 2, "Hashing payload", asset.Name);
        ReadOnlySpan<byte> bytes = payload.Span;

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        string sha256Hex = Convert.ToHexString(hash).ToLowerInvariant();

        context.ThrowIfCancellationRequested();
        context.ReportProgress(1, 2, "Inspecting byte distribution", asset.Name);

        int zeroCount = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0)
            {
                zeroCount++;
            }
        }

        double zeroRatio = bytes.Length > 0 ? (double)zeroCount / bytes.Length : 0.0;
        var findings = new List<ExtensionAnalysisFinding>
        {
            new(
                RuleId: "SAMPLE_PAYLOAD_DIGEST",
                Severity: ExtensionDiagnosticSeverity.Info,
                Message: $"Payload '{asset.Name}' is {bytes.Length} byte(s) (SHA-256: {sha256Hex}).",
                Properties: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["byteLength"] = bytes.Length.ToString(CultureInfo.InvariantCulture),
                    ["sha256"] = sha256Hex,
                    ["zeroRatio"] = zeroRatio.ToString("F4", CultureInfo.InvariantCulture)
                })
        };

        if (bytes.Length == 0)
        {
            findings.Add(new ExtensionAnalysisFinding(
                RuleId: "SAMPLE_EMPTY_PAYLOAD",
                Severity: ExtensionDiagnosticSeverity.Warning,
                Message: $"Asset '{asset.Name}' has an empty payload."));
        }

        context.ReportProgress(2, 2, "Completed", asset.Name);
        var report = new ExtensionAnalysisReport(
            asset.AssetId,
            $"Analyzed '{asset.Name}' ({bytes.Length} bytes, {findings.Count} finding(s)).",
            findings);

        return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(report));
    }

    public void Dispose()
    {
        _disposed = true;
    }
}

/// <summary>
/// Reference <see cref="IExtensionAssetExporter"/> demonstrating how a third-party exporter
/// generates a deterministic JSON sidecar artifact using explicit <see cref="OwnedBufferLease"/> ownership.
/// </summary>
public sealed class JsonManifestAssetExporterExtension : IExtensionAssetExporter
{
    public const string ExtensionId = "assetstudio.sample.json-exporter";
    public const string TargetFormatId = "asset-json";

    private static readonly ExtensionApiVersion ExtensionVersion = new(1, 0, 0);

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities =
        new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.AssetExporter,
                FormatIds: new[] { TargetFormatId },
                SupportedExtensions: new[] { ".json" },
                Priority: 10,
                ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: false,
                Description: "Exports asset descriptor and payload digest as a deterministic JSON metadata file.")
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "Sample JSON Metadata Exporter";
    public ExtensionApiVersion Version => ExtensionVersion;
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public static ExtensionManifest CreateManifest(string? sha256 = null)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = ExtensionId,
            Name = "Sample JSON Metadata Exporter",
            Version = ExtensionVersion.ToString(),
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "AssetStudioUtility.dll",
            EntryType = typeof(JsonManifestAssetExporterExtension).FullName ?? nameof(JsonManifestAssetExporterExtension),
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetExporter,
                    FormatIds = new[] { TargetFormatId },
                    SupportedExtensions = new[] { ".json" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = false,
                    Description = "Exports asset descriptor and payload digest as a deterministic JSON metadata file."
                }
            },
            RequiredPermissions = new[]
            {
                nameof(ExtensionPermissions.ReadFiles),
                nameof(ExtensionPermissions.WriteOutputFiles)
            },
            Sha256 = sha256 ?? string.Empty,
            Publisher = "AssetStudio SDK Samples",
            LicenseSpdx = "MIT"
        };
    }

    public ValueTask InitializeAsync(ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public bool CanExport(ExtensionAssetDescriptor asset, string targetFormatId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return asset is not null
            && !string.IsNullOrWhiteSpace(targetFormatId)
            && targetFormatId.Trim().Equals(TargetFormatId, StringComparison.OrdinalIgnoreCase);
    }

    public ValueTask<ExtensionResult<ExtensionExportArtifact>> ExportAsync(
        ExtensionExportRequest request,
        ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);

        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Cancelled());
        }

        if (request is null || request.Asset is null || request.SourcePayload is null)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Failure("Export request, asset, and payload are required."));
        }

        if (!CanExport(request.Asset, request.TargetFormatId))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Unsupported($"Target format '{request.TargetFormatId}' is not supported by {Id}."));
        }

        context.ReportProgress(0, 2, "Computing digest", request.Asset.Name);
        ReadOnlySpan<byte> sourceSpan = request.SourcePayload.Span;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(sourceSpan, hash);
        string sha256Hex = Convert.ToHexString(hash).ToLowerInvariant();

        context.ThrowIfCancellationRequested();
        context.ReportProgress(1, 2, "Serializing JSON artifact", request.Asset.Name);

        var document = new
        {
            assetId = request.Asset.AssetId,
            name = request.Asset.Name,
            assetKind = request.Asset.AssetKind,
            formatId = request.Asset.FormatId,
            byteLength = sourceSpan.Length,
            sha256 = sha256Hex
        };

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        if (context.Budget.MaxOutputBytes > 0 && jsonBytes.Length > context.Budget.MaxOutputBytes)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Failure(
                $"Serialized output ({jsonBytes.Length} bytes) exceeds MaxOutputBytes budget ({context.Budget.MaxOutputBytes})."));
        }

        string baseName = string.IsNullOrWhiteSpace(request.SuggestedFileName) ? request.Asset.Name : request.SuggestedFileName;
        string fileName = baseName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? baseName
            : $"{baseName}.json";

        OwnedBufferLease outputLease = OwnedBufferLease.CopyFrom(jsonBytes);
        var artifact = new ExtensionExportArtifact(fileName, "application/json", outputLease);

        context.ReportProgress(2, 2, "Completed", fileName);
        return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Success(artifact));
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
