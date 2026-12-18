#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Tasks;
using AssetStudio.Extensions;

namespace SampleAnalyzerPlugin;

/// <summary>
/// Read-only asset analyzer extension computing payload byte statistics and SHA-256 digest findings.
/// </summary>
public sealed class SampleAnalyzerExtension : IExtensionAnalyzer
{
    public const string ExtensionId = "example.assetstudio.analyzer";
    public const string GenericFormatId = "generic-asset";

    private static readonly ExtensionApiVersion ExtensionVersion = new(1, 0, 0);

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities =
        new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.Analyzer,
                FormatIds: new[] { GenericFormatId, "binary", "text" },
                SupportedExtensions: new[] { ".bin", ".dat", ".txt", ".json" },
                Priority: 10,
                ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true,
                Description: "Computes payload SHA-256 digest, zero-byte ratio, and printable ASCII ratio.")
        };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "SampleAnalyzerPlugin";
    public ExtensionApiVersion Version => ExtensionVersion;
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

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

        string format = asset.FormatId.Trim();
        return format.Equals(GenericFormatId, StringComparison.OrdinalIgnoreCase)
            || format.Equals("binary", StringComparison.OrdinalIgnoreCase)
            || format.Equals("text", StringComparison.OrdinalIgnoreCase);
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
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Failure(
                "Asset descriptor and payload lease are required."));
        }

        if (!CanAnalyze(asset))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Unsupported(
                $"Format '{asset.FormatId}' is not supported by {Id}."));
        }

        context.ReportProgress(0, 2, "Hashing payload", asset.Name);
        ReadOnlySpan<byte> bytes = payload.Span;

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        string sha256Hex = Convert.ToHexString(digest).ToLowerInvariant();

        context.ThrowIfCancellationRequested();
        context.ReportProgress(1, 2, "Scanning byte distribution", asset.Name);

        int zeroCount = 0;
        int printableAsciiCount = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte value = bytes[i];
            if (value == 0)
            {
                zeroCount++;
            }

            if ((value >= 0x20 && value <= 0x7E) || value is 0x09 or 0x0A or 0x0D)
            {
                printableAsciiCount++;
            }
        }

        double zeroRatio = bytes.Length > 0 ? (double)zeroCount / bytes.Length : 0.0;
        double printableRatio = bytes.Length > 0 ? (double)printableAsciiCount / bytes.Length : 0.0;

        var findings = new List<ExtensionAnalysisFinding>
        {
            new(
                RuleId: "ANALYZER_PAYLOAD_SUMMARY",
                Severity: ExtensionDiagnosticSeverity.Info,
                Message: $"Payload '{asset.Name}' is {bytes.Length} byte(s) (SHA-256: {sha256Hex}).",
                Properties: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["byteLength"] = bytes.Length.ToString(CultureInfo.InvariantCulture),
                    ["sha256"] = sha256Hex,
                    ["zeroRatio"] = zeroRatio.ToString("F4", CultureInfo.InvariantCulture),
                    ["printableAsciiRatio"] = printableRatio.ToString("F4", CultureInfo.InvariantCulture)
                })
        };

        if (bytes.Length == 0)
        {
            findings.Add(new ExtensionAnalysisFinding(
                RuleId: "ANALYZER_EMPTY_PAYLOAD",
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
