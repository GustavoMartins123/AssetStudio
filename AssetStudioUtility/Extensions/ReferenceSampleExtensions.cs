#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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

    public static ExtensionManifest CreateManifest(
        string? sha256 = null,
        ExtensionIsolationMode isolationMode = ExtensionIsolationMode.TrustedInProcess)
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
            IsolationMode = isolationMode,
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

    public static ExtensionManifest CreateManifest(
        string? sha256 = null,
        ExtensionIsolationMode isolationMode = ExtensionIsolationMode.TrustedInProcess)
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
            IsolationMode = isolationMode,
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

/// <summary>
/// Reference <see cref="IExtensionContainerReader"/> parsing a deterministic binary archive format
/// (<c>ASAR</c>) with streaming header inspection and explicit <see cref="OwnedStreamLease"/> handling.
/// </summary>
public sealed class SimpleArchiveContainerReaderExtension : IExtensionContainerReader
{
    public const string ExtensionId = "assetstudio.sample.archive-reader";
    public const string ContainerFormatId = "sample-asarc";
    private static readonly byte[] Magic = { (byte)'A', (byte)'S', (byte)'A', (byte)'R' };

    private static readonly ExtensionApiVersion ExtensionVersion = new(1, 0, 0);

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities =
        new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.ContainerReader,
                FormatIds: new[] { ContainerFormatId },
                SupportedExtensions: new[] { ".asarc" },
                Priority: 10,
                ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true,
                Description: "Reads deterministic sample binary container archives (ASAR v1).")
        };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "Sample Archive Container Reader";
    public ExtensionApiVersion Version => ExtensionVersion;
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public static ExtensionManifest CreateManifest(
        string? sha256 = null,
        ExtensionIsolationMode isolationMode = ExtensionIsolationMode.TrustedInProcess)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = ExtensionId,
            Name = "Sample Archive Container Reader",
            Version = ExtensionVersion.ToString(),
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "AssetStudioUtility.dll",
            EntryType = typeof(SimpleArchiveContainerReaderExtension).FullName ?? nameof(SimpleArchiveContainerReaderExtension),
            IsolationMode = isolationMode,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.ContainerReader,
                    FormatIds = new[] { ContainerFormatId },
                    SupportedExtensions = new[] { ".asarc" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true,
                    Description = "Reads deterministic sample binary container archives (ASAR v1)."
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Sha256 = sha256 ?? string.Empty,
            Publisher = "AssetStudio SDK Samples",
            LicenseSpdx = "MIT"
        };
    }

    public static byte[] BuildSampleArchive(IReadOnlyList<(string RelativePath, byte[] Content, string FormatId)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var encodedPaths = new byte[entries.Count][];
        var encodedFormats = new byte[entries.Count][];
        long headerSize = 12; // magic(4) + version(4) + count(4)

        for (int i = 0; i < entries.Count; i++)
        {
            encodedPaths[i] = Encoding.UTF8.GetBytes(entries[i].RelativePath);
            encodedFormats[i] = Encoding.UTF8.GetBytes(entries[i].FormatId ?? string.Empty);
            headerSize += 2 + encodedPaths[i].Length + 8 + 8 + 2 + encodedFormats[i].Length;
        }

        using var ms = new MemoryStream();
        Span<byte> u32 = stackalloc byte[4];
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> i64 = stackalloc byte[8];

        ms.Write(Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 1u);
        ms.Write(u32);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)entries.Count);
        ms.Write(u32);

        long dataOffset = headerSize;
        for (int i = 0; i < entries.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(u16, checked((ushort)encodedPaths[i].Length));
            ms.Write(u16);
            ms.Write(encodedPaths[i]);

            BinaryPrimitives.WriteInt64LittleEndian(i64, dataOffset);
            ms.Write(i64);
            long contentLen = entries[i].Content?.Length ?? 0;
            BinaryPrimitives.WriteInt64LittleEndian(i64, contentLen);
            ms.Write(i64);

            BinaryPrimitives.WriteUInt16LittleEndian(u16, checked((ushort)encodedFormats[i].Length));
            ms.Write(u16);
            ms.Write(encodedFormats[i]);

            dataOffset += contentLen;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Content is { Length: > 0 } content)
            {
                ms.Write(content);
            }
        }

        return ms.ToArray();
    }

    public ValueTask InitializeAsync(ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public bool CanRead(ReadOnlySpan<byte> headerBytes, string fileName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return headerBytes.Length >= Magic.Length && headerBytes.Slice(0, Magic.Length).SequenceEqual(Magic);
    }

    public async ValueTask<ExtensionResult<ExtensionContainerContents>> ReadContainerAsync(
        OwnedStreamLease streamLease,
        string sourceName,
        ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);

        if (context.CancellationToken.IsCancellationRequested)
        {
            return ExtensionResult<ExtensionContainerContents>.Cancelled();
        }

        if (streamLease is null)
        {
            return ExtensionResult<ExtensionContainerContents>.Failure("Container stream lease is required.");
        }

        Stream stream = streamLease.Stream;
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        byte[] header = new byte[12];
        int headerRead = await ReadExactOrPartialAsync(stream, header, context.CancellationToken).ConfigureAwait(false);
        if (headerRead < Magic.Length || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            return ExtensionResult<ExtensionContainerContents>.Unsupported(
                $"Container '{sourceName}' does not begin with ASAR header magic.");
        }

        if (headerRead < 12)
        {
            return ExtensionResult<ExtensionContainerContents>.Failure($"Truncated ASAR header in '{sourceName}'.");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        if (version != 1u)
        {
            return ExtensionResult<ExtensionContainerContents>.Unsupported(
                $"Unsupported ASAR container version {version} in '{sourceName}'.");
        }

        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        var entries = new List<ExtensionContainerEntry>((int)Math.Min(entryCount, 64u));
        byte[] smallBuf = new byte[16];
        long? streamLength = stream.CanSeek ? stream.Length : null;

        for (uint i = 0; i < entryCount; i++)
        {
            context.ThrowIfCancellationRequested();

            if (await ReadExactOrPartialAsync(stream, smallBuf.AsMemory(0, 2), context.CancellationToken).ConfigureAwait(false) < 2)
            {
                return ExtensionResult<ExtensionContainerContents>.Failure($"Truncated entry path length at entry {i}.");
            }

            int pathLen = BinaryPrimitives.ReadUInt16LittleEndian(smallBuf.AsSpan(0, 2));
            byte[] pathBytes = ArrayPool<byte>.Shared.Rent(Math.Max(1, pathLen));
            string relPath;
            try
            {
                if (pathLen > 0
                    && await ReadExactOrPartialAsync(stream, pathBytes.AsMemory(0, pathLen), context.CancellationToken).ConfigureAwait(false) < pathLen)
                {
                    return ExtensionResult<ExtensionContainerContents>.Failure($"Truncated entry path at entry {i}.");
                }

                relPath = Encoding.UTF8.GetString(pathBytes, 0, pathLen);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pathBytes);
            }

            if (await ReadExactOrPartialAsync(stream, smallBuf.AsMemory(0, 16), context.CancellationToken).ConfigureAwait(false) < 16)
            {
                return ExtensionResult<ExtensionContainerContents>.Failure($"Truncated entry offsets at entry {i}.");
            }

            long offset = BinaryPrimitives.ReadInt64LittleEndian(smallBuf.AsSpan(0, 8));
            long length = BinaryPrimitives.ReadInt64LittleEndian(smallBuf.AsSpan(8, 8));
            if (offset < 0 || length < 0 || (streamLength.HasValue && offset + length > streamLength.Value))
            {
                return ExtensionResult<ExtensionContainerContents>.Failure($"Entry '{relPath}' has out-of-range bounds [{offset}, +{length}].");
            }

            if (await ReadExactOrPartialAsync(stream, smallBuf.AsMemory(0, 2), context.CancellationToken).ConfigureAwait(false) < 2)
            {
                return ExtensionResult<ExtensionContainerContents>.Failure($"Truncated format ID length at entry {i}.");
            }

            int formatLen = BinaryPrimitives.ReadUInt16LittleEndian(smallBuf.AsSpan(0, 2));
            string? formatId = null;
            if (formatLen > 0)
            {
                byte[] fmtBytes = ArrayPool<byte>.Shared.Rent(formatLen);
                try
                {
                    if (await ReadExactOrPartialAsync(stream, fmtBytes.AsMemory(0, formatLen), context.CancellationToken).ConfigureAwait(false) < formatLen)
                    {
                        return ExtensionResult<ExtensionContainerContents>.Failure($"Truncated format ID at entry {i}.");
                    }

                    formatId = Encoding.UTF8.GetString(fmtBytes, 0, formatLen);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(fmtBytes);
                }
            }

            entries.Add(new ExtensionContainerEntry(relPath, offset, length, formatId));
        }

        context.ReportProgress((int)entryCount, (int)entryCount, "Completed", sourceName);
        return ExtensionResult<ExtensionContainerContents>.Success(new ExtensionContainerContents(ContainerFormatId, entries));
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private static async ValueTask<int> ReadExactOrPartialAsync(Stream stream, Memory<byte> buffer, System.Threading.CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.Slice(total), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}

/// <summary>
/// Reference lossless <see cref="IExtensionCodec"/> implementing framed run-length encoding (<c>ARLE</c>)
/// that bridges cleanly to <see cref="BlockCompressionRegistry"/> both in-process and out-of-process.
/// </summary>
public sealed class RunLengthBlockCodecExtension : IExtensionCodec
{
    public const string ExtensionId = "assetstudio.sample.rle-codec";
    public const string CodecFormatId = "sample-rle";
    public const int DefaultNumericCodecId = 61;
    private static readonly byte[] Magic = { (byte)'A', (byte)'R', (byte)'L', (byte)'E' };

    private static readonly ExtensionApiVersion ExtensionVersion = new(1, 0, 0);

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities =
        new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.Codec,
                FormatIds: new[] { CodecFormatId, $"codec:{DefaultNumericCodecId}" },
                SupportedExtensions: new[] { ".arle" },
                Priority: 20,
                ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true,
                Description: "Lossless framed run-length block compression/decompression codec (ARLE).")
        };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "Sample Run-Length Block Codec";
    public ExtensionApiVersion Version => ExtensionVersion;
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;
    public bool SupportsCompression => true;

    public static ExtensionManifest CreateManifest(
        string? sha256 = null,
        ExtensionIsolationMode isolationMode = ExtensionIsolationMode.TrustedInProcess)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = ExtensionId,
            Name = "Sample Run-Length Block Codec",
            Version = ExtensionVersion.ToString(),
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "AssetStudioUtility.dll",
            EntryType = typeof(RunLengthBlockCodecExtension).FullName ?? nameof(RunLengthBlockCodecExtension),
            IsolationMode = isolationMode,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Codec,
                    FormatIds = new[] { CodecFormatId, $"codec:{DefaultNumericCodecId}" },
                    SupportedExtensions = new[] { ".arle" },
                    Priority = 20,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true,
                    Description = "Lossless framed run-length block compression/decompression codec (ARLE)."
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Sha256 = sha256 ?? string.Empty,
            Publisher = "AssetStudio SDK Samples",
            LicenseSpdx = "MIT"
        };
    }

    public static byte[] CompressBytes(ReadOnlySpan<byte> raw)
    {
        using var ms = new MemoryStream(Math.Max(16, raw.Length / 2 + 8));
        ms.Write(Magic);
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenBytes, checked((uint)raw.Length));
        ms.Write(lenBytes);

        int i = 0;
        while (i < raw.Length)
        {
            // Measure identical byte run.
            int runLen = 1;
            byte val = raw[i];
            while (i + runLen < raw.Length && runLen < 128 && raw[i + runLen] == val)
            {
                runLen++;
            }

            if (runLen >= 3)
            {
                ms.WriteByte((byte)(0x80 | (runLen - 1)));
                ms.WriteByte(val);
                i += runLen;
            }
            else
            {
                int litStart = i;
                int litLen = 0;
                while (i < raw.Length && litLen < 128)
                {
                    if (i + 2 < raw.Length && raw[i] == raw[i + 1] && raw[i] == raw[i + 2])
                    {
                        break;
                    }

                    i++;
                    litLen++;
                }

                if (litLen == 0)
                {
                    litLen = 1;
                    i++;
                }

                ms.WriteByte((byte)(litLen - 1));
                ms.Write(raw.Slice(litStart, litLen));
            }
        }

        return ms.ToArray();
    }

    public ValueTask InitializeAsync(ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public bool CanHandleCodec(string codecId, int? numericCodecId, ReadOnlySpan<byte> headerBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (numericCodecId == DefaultNumericCodecId)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(codecId))
        {
            string trimmed = codecId.Trim();
            if (trimmed.Equals(CodecFormatId, StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals($"codec:{DefaultNumericCodecId}", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals(DefaultNumericCodecId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return headerBytes.Length >= Magic.Length && headerBytes.Slice(0, Magic.Length).SequenceEqual(Magic);
    }

    public ValueTask<ExtensionResult<ExtensionCodecResult>> CompressAsync(
        ExtensionCodecRequest request,
        ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);

        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Cancelled());
        }

        if (request is null || request.InputPayload is null)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure("Codec request and input payload are required."));
        }

        if (!CanHandleCodec(request.CodecId, request.NumericCodecId, ReadOnlySpan<byte>.Empty))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Unsupported($"Codec '{request.CodecId}' is not supported by {Id}."));
        }

        byte[] compressed = CompressBytes(request.InputPayload.Span);
        if (context.Budget.MaxOutputBytes > 0 && compressed.Length > context.Budget.MaxOutputBytes)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure(
                $"Compressed output ({compressed.Length} bytes) exceeds MaxOutputBytes budget ({context.Budget.MaxOutputBytes})."));
        }

        OwnedBufferLease outputLease = OwnedBufferLease.CopyFrom(compressed);
        var result = new ExtensionCodecResult(
            CodecFormatId,
            outputLease,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["inputLength"] = request.InputPayload.Length.ToString(CultureInfo.InvariantCulture),
                ["outputLength"] = compressed.Length.ToString(CultureInfo.InvariantCulture)
            });
        return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Success(result));
    }

    public ValueTask<ExtensionResult<ExtensionCodecResult>> DecompressAsync(
        ExtensionCodecRequest request,
        ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);

        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Cancelled());
        }

        if (request is null || request.InputPayload is null)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure("Codec request and input payload are required."));
        }

        ReadOnlySpan<byte> input = request.InputPayload.Span;
        if (!CanHandleCodec(request.CodecId, request.NumericCodecId, input))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Unsupported($"Codec '{request.CodecId}' is not supported by {Id}."));
        }

        if (input.Length < 8 || !input.Slice(0, Magic.Length).SequenceEqual(Magic))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure("Invalid ARLE frame header."));
        }

        uint expectedLen = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(4, 4));
        if (request.ExpectedOutputLength >= 0 && request.ExpectedOutputLength != expectedLen)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure(
                $"ARLE header length ({expectedLen}) does not match expected output length ({request.ExpectedOutputLength})."));
        }

        if (context.Budget.MaxOutputBytes > 0 && expectedLen > context.Budget.MaxOutputBytes)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure(
                $"Decompressed output ({expectedLen} bytes) exceeds MaxOutputBytes budget ({context.Budget.MaxOutputBytes})."));
        }

        int outSize = checked((int)expectedLen);
        if (outSize == 0)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Success(
                new ExtensionCodecResult(CodecFormatId, OwnedBufferLease.Empty())));
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(outSize);
        int src = 8;
        int dst = 0;
        try
        {
            while (src < input.Length)
            {
                context.ThrowIfCancellationRequested();
                byte control = input[src++];
                int count = (control & 0x7F) + 1;

                if (dst + count > outSize)
                {
                    ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                    return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure("ARLE stream overflows declared uncompressed length."));
                }

                if ((control & 0x80) != 0)
                {
                    if (src >= input.Length)
                    {
                        ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                        return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure("Truncated ARLE run packet."));
                    }

                    byte value = input[src++];
                    rented.AsSpan(dst, count).Fill(value);
                    dst += count;
                }
                else
                {
                    if (src + count > input.Length)
                    {
                        ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                        return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure("Truncated ARLE literal packet."));
                    }

                    input.Slice(src, count).CopyTo(rented.AsSpan(dst, count));
                    src += count;
                    dst += count;
                }
            }

            if (dst != outSize)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Failure(
                    $"ARLE decoded {dst} byte(s), expected {outSize} byte(s)."));
            }

            OwnedBufferLease lease = OwnedBufferLease.Wrap(
                rented,
                0,
                outSize,
                () => ArrayPool<byte>.Shared.Return(rented, clearArray: false));
            var result = new ExtensionCodecResult(
                CodecFormatId,
                lease,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["compressedLength"] = input.Length.ToString(CultureInfo.InvariantCulture),
                    ["decompressedLength"] = outSize.ToString(CultureInfo.InvariantCulture)
                });
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Success(result));
        }
        catch (OperationCanceledException)
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: false);
            return ValueTask.FromResult(ExtensionResult<ExtensionCodecResult>.Cancelled());
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }
}

/// <summary>
/// Reference <see cref="IExtensionMaterialInterpreter"/> mapping standard metallic-smoothness shader properties
/// into normalized PBR metallic-roughness descriptors.
/// </summary>
public sealed class StandardPbrMaterialInterpreterExtension : IExtensionMaterialInterpreter
{
    public const string ExtensionId = "assetstudio.sample.pbr-material";
    public const string MaterialFormatId = "sample-pbr-material";

    private static readonly ExtensionApiVersion ExtensionVersion = new(1, 0, 0);

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities =
        new[]
        {
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.MaterialInterpreter,
                FormatIds: new[] { MaterialFormatId, "standard", "urp-lit", "hdrp-lit" },
                SupportedExtensions: new[] { ".mat" },
                Priority: 10,
                ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true,
                Description: "Normalizes Standard/URP/HDRP shader properties into PBR metallic-roughness bindings.")
        };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "Sample PBR Material Interpreter";
    public ExtensionApiVersion Version => ExtensionVersion;
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public static ExtensionManifest CreateManifest(
        string? sha256 = null,
        ExtensionIsolationMode isolationMode = ExtensionIsolationMode.TrustedInProcess)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = ExtensionId,
            Name = "Sample PBR Material Interpreter",
            Version = ExtensionVersion.ToString(),
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "AssetStudioUtility.dll",
            EntryType = typeof(StandardPbrMaterialInterpreterExtension).FullName ?? nameof(StandardPbrMaterialInterpreterExtension),
            IsolationMode = isolationMode,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.MaterialInterpreter,
                    FormatIds = new[] { MaterialFormatId, "standard", "urp-lit", "hdrp-lit" },
                    SupportedExtensions = new[] { ".mat" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true,
                    Description = "Normalizes Standard/URP/HDRP shader properties into PBR metallic-roughness bindings."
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

    public bool CanInterpret(ExtensionMaterialInput material)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (material is null || string.IsNullOrWhiteSpace(material.ShaderName))
        {
            return false;
        }

        string shader = material.ShaderName.Trim();
        return shader.Equals("Standard", StringComparison.OrdinalIgnoreCase)
            || shader.Equals("Standard (Specular setup)", StringComparison.OrdinalIgnoreCase)
            || shader.Contains("Lit", StringComparison.OrdinalIgnoreCase)
            || shader.Contains("PBR", StringComparison.OrdinalIgnoreCase);
    }

    public ValueTask<ExtensionResult<ExtensionMaterialDescription>> InterpretMaterialAsync(
        ExtensionMaterialInput material,
        ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(context);

        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionMaterialDescription>.Cancelled());
        }

        if (material is null)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionMaterialDescription>.Failure("Material input is required."));
        }

        if (!CanInterpret(material))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionMaterialDescription>.Unsupported(
                $"Shader '{material.ShaderName}' is not supported by {Id}."));
        }

        var scalars = new Dictionary<string, float>(StringComparer.Ordinal);
        float metallic = ReadFloat(material.FloatProperties, "_Metallic", 0.0f);
        float smoothness = material.FloatProperties.TryGetValue("_Smoothness", out float sVal)
            ? sVal
            : ReadFloat(material.FloatProperties, "_Glossiness", 0.5f);
        float roughness = Math.Clamp(1.0f - smoothness, 0.0f, 1.0f);

        scalars["metallic"] = Math.Clamp(metallic, 0.0f, 1.0f);
        scalars["smoothness"] = Math.Clamp(smoothness, 0.0f, 1.0f);
        scalars["roughness"] = roughness;

        if (material.FloatProperties.TryGetValue("_BumpScale", out float bumpScale))
        {
            scalars["bumpScale"] = bumpScale;
        }

        if (material.FloatProperties.TryGetValue("_Cutoff", out float cutoff))
        {
            scalars["alphaCutoff"] = Math.Clamp(cutoff, 0.0f, 1.0f);
        }

        if (material.FloatProperties.TryGetValue("_OcclusionStrength", out float occ))
        {
            scalars["occlusionStrength"] = Math.Clamp(occ, 0.0f, 1.0f);
        }

        var textures = new Dictionary<string, string>(StringComparer.Ordinal);
        MapTexture(material.TextureSlots, textures, "baseColorTexture", "_BaseMap", "_MainTex");
        MapTexture(material.TextureSlots, textures, "normalTexture", "_BumpMap", "_NormalMap");
        MapTexture(material.TextureSlots, textures, "metallicRoughnessTexture", "_MetallicGlossMap", "_MaskMap");
        MapTexture(material.TextureSlots, textures, "occlusionTexture", "_OcclusionMap");
        MapTexture(material.TextureSlots, textures, "emissiveTexture", "_EmissionMap");

        var description = new ExtensionMaterialDescription(
            "PBR_MetallicRoughness",
            scalars,
            textures);

        return ValueTask.FromResult(ExtensionResult<ExtensionMaterialDescription>.Success(description));
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private static float ReadFloat(IReadOnlyDictionary<string, float> props, string key, float fallback)
        => props.TryGetValue(key, out float value) ? value : fallback;

    private static void MapTexture(
        IReadOnlyDictionary<string, string> source,
        Dictionary<string, string> target,
        string targetSlot,
        params string[] candidateKeys)
    {
        for (int i = 0; i < candidateKeys.Length; i++)
        {
            if (source.TryGetValue(candidateKeys[i], out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                target[targetSlot] = value;
                return;
            }
        }
    }
}
