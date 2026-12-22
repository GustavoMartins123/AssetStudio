#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Extensions;

/// <summary>
/// Canonical typed and versioned communication contract for the out-of-process
/// <c>plugin-worker --jsonrpc-stdio</c> JSON-RPC 2.0 protocol shared by
/// <see cref="ProcessJsonRpcExtensionRunner"/>, <see cref="PluginRuntimeManager"/>,
/// and <c>AssetStudio.CLI</c>.
/// </summary>
public static class ExtensionWorkerProtocol
{
    public const string JsonRpcVersion = "2.0";
    public const int CurrentProtocolVersion = 1;

    public static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static JsonElement DefaultRequestId { get; } = CreateDefaultRequestId();

    /// <summary>
    /// Validates an inbound optional <c>protocolVersion</c> field.
    /// Omitted (<see langword="null"/>) values are accepted for backward compatibility with legacy envelopes;
    /// values less than 1 or greater than <see cref="CurrentProtocolVersion"/> are rejected.
    /// </summary>
    public static bool TryValidateProtocolVersion(int? protocolVersion, out string? errorMessage)
    {
        if (!protocolVersion.HasValue)
        {
            errorMessage = null;
            return true;
        }

        if (protocolVersion.Value > CurrentProtocolVersion)
        {
            errorMessage = $"Unsupported worker protocolVersion {protocolVersion.Value}; supported version is {CurrentProtocolVersion} or earlier.";
            return false;
        }

        if (protocolVersion.Value < 1)
        {
            errorMessage = $"Invalid worker protocolVersion {protocolVersion.Value}; expected a value between 1 and {CurrentProtocolVersion}.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public static IReadOnlyList<ExtensionWorkerDiagnosticWire> ToWireDiagnostics(
        IReadOnlyList<ExtensionDiagnostic>? diagnostics)
    {
        if (diagnostics is null || diagnostics.Count == 0)
        {
            return Array.Empty<ExtensionWorkerDiagnosticWire>();
        }

        var list = new ExtensionWorkerDiagnosticWire[diagnostics.Count];
        for (int i = 0; i < diagnostics.Count; i++)
        {
            list[i] = ExtensionWorkerDiagnosticWire.FromDiagnostic(diagnostics[i]);
        }

        return list;
    }

    private static JsonElement CreateDefaultRequestId()
    {
        using var doc = JsonDocument.Parse("1");
        return doc.RootElement.Clone();
    }
}

public sealed record ExtensionWorkerRequestEnvelope
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = ExtensionWorkerProtocol.JsonRpcVersion;

    [JsonPropertyName("protocolVersion")]
    public int? ProtocolVersion { get; init; } = ExtensionWorkerProtocol.CurrentProtocolVersion;

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    [JsonPropertyName("params")]
    public ExtensionWorkerRequestParams? Params { get; init; }
}

public sealed record ExtensionWorkerRequestParams
{
    public string ExtensionId { get; init; } = string.Empty;
    public string EntryAssembly { get; init; } = string.Empty;
    public string EntryType { get; init; } = string.Empty;
    public string? PackageRootDirectory { get; init; }
    public string? ManifestJson { get; init; }
    public string? ExpectedSha256 { get; init; }
    public bool RequireIntegrityCheck { get; init; } = true;
    public string? ScopedOutputRoot { get; init; }
    public long MaxOutputBytes { get; init; }
    public long MaxMemoryBytes { get; init; }
    public long TimeoutMs { get; init; } = 30_000;
    public string? InputPayloadFile { get; init; }
    public string? OutputPayloadFile { get; init; }
    public string? PayloadJsonFile { get; init; }
    public string? ResponseJsonFile { get; init; }
    public string PayloadJson { get; init; } = string.Empty;
}

public sealed record ExtensionWorkerResponseEnvelope
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = ExtensionWorkerProtocol.JsonRpcVersion;

    [JsonPropertyName("protocolVersion")]
    public int? ProtocolVersion { get; init; }

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("result")]
    public JsonElement? Result { get; init; }

    [JsonPropertyName("error")]
    public ExtensionWorkerErrorObject? Error { get; init; }
}

public sealed record ExtensionWorkerResponseEnvelope<TResult>
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = ExtensionWorkerProtocol.JsonRpcVersion;

    [JsonPropertyName("protocolVersion")]
    public int? ProtocolVersion { get; init; } = ExtensionWorkerProtocol.CurrentProtocolVersion;

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("result")]
    public TResult? Result { get; init; }

    [JsonPropertyName("error")]
    public ExtensionWorkerErrorObject? Error { get; init; }
}

public sealed record ExtensionWorkerErrorObject(
    int Code,
    string? Message,
    ExtensionWorkerErrorData? Data = null);

public sealed record ExtensionWorkerErrorData(
    string? DiagnosticCode = null,
    string? Status = null,
    string? Detail = null,
    IReadOnlyList<ExtensionWorkerDiagnosticWire>? Diagnostics = null);

public sealed record ExtensionWorkerResultEnvelope
{
    public ExtensionOperationStatus? Status { get; init; }
    public JsonElement? Data { get; init; }
    public string? ErrorMessage { get; init; }
    public string? OutputPayloadFile { get; init; }
    public long OutputPayloadLength { get; init; }
    public IReadOnlyList<ExtensionWorkerDiagnosticWire>? Diagnostics { get; init; }
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record ExtensionWorkerResultEnvelope<TData>
{
    public ExtensionOperationStatus? Status { get; init; }
    public TData? Data { get; init; }
    public string? ErrorMessage { get; init; }
    public string? OutputPayloadFile { get; init; }
    public long OutputPayloadLength { get; init; }
    public IReadOnlyList<ExtensionWorkerDiagnosticWire>? Diagnostics { get; init; }
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record ExtensionWorkerDiagnosticWire(
    string? Code,
    ExtensionDiagnosticSeverity Severity,
    string? Message,
    string? SourceExtensionId = null,
    string? Detail = null)
{
    public static ExtensionWorkerDiagnosticWire FromDiagnostic(ExtensionDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return new ExtensionWorkerDiagnosticWire(
            diagnostic.Code,
            diagnostic.Severity,
            diagnostic.Message,
            diagnostic.SourceExtensionId,
            diagnostic.Detail);
    }

    public ExtensionDiagnostic ToDiagnostic(string? fallbackExtensionId = null)
    {
        return new ExtensionDiagnostic(
            string.IsNullOrEmpty(Code) ? "EXT_OOP_DIAG" : Code,
            Severity,
            Message ?? string.Empty,
            SourceExtensionId ?? fallbackExtensionId,
            Detail);
    }
}

public sealed record ExtensionWorkerAssetWire(
    string AssetId = "asset-0",
    string Name = "asset.bin",
    string AssetKind = "Binary",
    string FormatId = "generic-asset",
    long ByteLength = 0,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public static ExtensionWorkerAssetWire FromDescriptor(ExtensionAssetDescriptor asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return new ExtensionWorkerAssetWire(
            asset.AssetId,
            asset.Name,
            asset.AssetKind,
            asset.FormatId,
            asset.ByteLength,
            asset.Metadata);
    }

    public ExtensionAssetDescriptor ToDescriptor()
        => new(AssetId, Name, AssetKind, FormatId, ByteLength, Metadata);
}

public sealed record ExtensionWorkerBareHealthPingData(
    int Pid,
    string ApiVersion,
    string ExtensionId);

public sealed record ExtensionWorkerHealthPingData(
    int Pid,
    string ExtensionId,
    string Name,
    string Version,
    string TargetApiVersion,
    IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities);

public sealed record ExtensionWorkerContainerReadRequest(
    string SourceName);

public sealed record ExtensionWorkerContainerEntryWire(
    string RelativePath,
    long Offset,
    long Length,
    string? FormatId = null);

public sealed record ExtensionWorkerContainerContentsWire(
    string ContainerFormatId,
    IReadOnlyList<ExtensionWorkerContainerEntryWire>? Entries = null);

public sealed record ExtensionWorkerCodecInvokeRequest(
    string CodecId = "",
    int? NumericCodecId = null,
    long ExpectedOutputLength = -1,
    IReadOnlyDictionary<string, string>? Parameters = null);

public sealed record ExtensionWorkerCodecResultWire(
    string? CodecId = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    long OutputLength = 0,
    string? OutputBase64 = null);

public sealed record ExtensionWorkerAssetRequest(
    ExtensionWorkerAssetWire? Asset = null);

public sealed record ExtensionWorkerVariantResultWire(
    string? NormalizedFormatId = null,
    long OutputLength = 0,
    string? OutputBase64 = null);

public sealed record ExtensionWorkerDecodedAssetWire(
    string? DecodedFormatId = null,
    IReadOnlyDictionary<string, string>? Attributes = null,
    long OutputLength = 0,
    string? OutputBase64 = null);

public sealed record ExtensionWorkerExportInvokeRequest(
    ExtensionWorkerAssetWire? Asset = null,
    string? TargetFormatId = null,
    string? SuggestedFileName = null,
    bool? WriteToScopedOutput = null,
    string? OutputRelativePath = null);

public sealed record ExtensionWorkerExportResultWire(
    string? RelativeFileName = null,
    string? MimeType = null,
    string? WrittenPath = null,
    long OutputLength = 0,
    string? OutputBase64 = null);

public sealed record ExtensionWorkerPreviewResultWire(
    string? MediaType = null,
    int Width = 0,
    int Height = 0,
    long OutputLength = 0,
    string? OutputBase64 = null);

public sealed record ExtensionWorkerMaterialInvokeRequest(
    string? MaterialName = null,
    string? ShaderName = null,
    IReadOnlyDictionary<string, float>? FloatProperties = null,
    IReadOnlyDictionary<string, string>? TextureSlots = null);

public sealed record ExtensionWorkerMaterialResultWire(
    string? ShadingModel = null,
    IReadOnlyDictionary<string, float>? ResolvedScalars = null,
    IReadOnlyDictionary<string, string>? ResolvedTextureBindings = null);

public sealed record ExtensionWorkerEditInvokeRequest(
    ExtensionWorkerAssetWire? Asset = null,
    string? OperationKind = null,
    IReadOnlyDictionary<string, string>? Arguments = null);

public sealed record ExtensionWorkerEditResultWire(
    string? Summary = null,
    long OutputLength = 0,
    string? OutputBase64 = null);

public sealed record ExtensionWorkerAnalysisFindingWire(
    string RuleId,
    ExtensionDiagnosticSeverity Severity,
    string Message,
    IReadOnlyDictionary<string, string>? Properties = null);

public sealed record ExtensionWorkerAnalysisReportWire(
    string? AssetId = null,
    string? Summary = null,
    IReadOnlyList<ExtensionWorkerAnalysisFindingWire>? Findings = null);
