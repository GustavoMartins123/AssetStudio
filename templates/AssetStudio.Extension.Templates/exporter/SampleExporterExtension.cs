#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Extensions;

namespace SampleExporterPlugin;

/// <summary>
/// Dual-capability AssetStudio extension implementing both <see cref="IExtensionAssetExporter"/>
/// (deterministic JSON metadata sidecar exporter) and <see cref="IExtensionContainerReader"/>
/// (streaming binary <c>SPAK</c> container reader).
/// </summary>
public sealed class SampleExporterExtension : IExtensionAssetExporter, IExtensionContainerReader
{
    public const string ExtensionId = "example.assetstudio.exporter";
    public const string TargetFormatId = "sample-export-json";
    public const string ContainerFormatId = "sample-pack";

    private static readonly byte[] ContainerMagic = { (byte)'S', (byte)'P', (byte)'A', (byte)'K' };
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
                Description: "Exports asset descriptor and payload digest as a deterministic JSON metadata file."),
            new ExtensionCapabilityDescriptor(
                ExtensionCapabilityKind.ContainerReader,
                FormatIds: new[] { ContainerFormatId },
                SupportedExtensions: new[] { ".spak" },
                Priority: 10,
                ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                IsReadOnly: true,
                Description: "Reads streaming SPAK v1 container archives.")
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "SampleExporterPlugin";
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
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Failure(
                "Export request, asset descriptor, and source payload are required."));
        }

        if (!CanExport(request.Asset, request.TargetFormatId))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Unsupported(
                $"Target format '{request.TargetFormatId}' is not supported by {Id}."));
        }

        context.ReportProgress(0, 2, "Computing digest", request.Asset.Name);
        ReadOnlySpan<byte> payloadSpan = request.SourcePayload.Span;

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(payloadSpan, digest);
        string sha256Hex = Convert.ToHexString(digest).ToLowerInvariant();

        context.ThrowIfCancellationRequested();
        context.ReportProgress(1, 2, "Serializing JSON export", request.Asset.Name);

        var document = new
        {
            exporterId = Id,
            assetId = request.Asset.AssetId,
            name = request.Asset.Name,
            assetKind = request.Asset.AssetKind,
            formatId = request.Asset.FormatId,
            byteLength = payloadSpan.Length,
            sha256 = sha256Hex
        };

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        if (context.Budget.MaxOutputBytes > 0 && jsonBytes.Length > context.Budget.MaxOutputBytes)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Failure(
                $"Serialized export ({jsonBytes.Length} bytes) exceeds MaxOutputBytes budget ({context.Budget.MaxOutputBytes})."));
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

    public bool CanRead(ReadOnlySpan<byte> headerBytes, string fileName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (headerBytes.Length >= ContainerMagic.Length)
        {
            return headerBytes.Slice(0, ContainerMagic.Length).SequenceEqual(ContainerMagic);
        }

        return !string.IsNullOrWhiteSpace(fileName)
            && fileName.EndsWith(".spak", StringComparison.OrdinalIgnoreCase);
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
        if (!await TryReadExactAsync(stream, header, context.CancellationToken).ConfigureAwait(false))
        {
            return ExtensionResult<ExtensionContainerContents>.Unsupported(
                $"Input '{sourceName}' is shorter than the SPAK container header.");
        }

        if (!header.AsSpan(0, 4).SequenceEqual(ContainerMagic))
        {
            return ExtensionResult<ExtensionContainerContents>.Unsupported(
                $"Input '{sourceName}' does not begin with SPAK magic bytes.");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        if (version != 1u)
        {
            return ExtensionResult<ExtensionContainerContents>.Unsupported(
                $"Unsupported SPAK container version {version}.");
        }

        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        long streamLength = stream.CanSeek ? stream.Length : -1L;

        // Grow lazily from validated stream records rather than pre-allocating from untrusted header counts.
        var entries = new List<ExtensionContainerEntry>();
        byte[] fixedFields = new byte[18];
        byte[] stringScratch = ArrayPool<byte>.Shared.Rent(256);

        try
        {
            for (uint i = 0; i < entryCount; i++)
            {
                context.ThrowIfCancellationRequested();

                if (!await TryReadExactAsync(stream, fixedFields.AsMemory(0, 2), context.CancellationToken).ConfigureAwait(false))
                {
                    return ExtensionResult<ExtensionContainerContents>.Failure(
                        $"Truncated SPAK entry table at entry {i} while reading path length.");
                }

                ushort pathLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedFields.AsSpan(0, 2));
                if (pathLen > stringScratch.Length)
                {
                    ArrayPool<byte>.Shared.Return(stringScratch, clearArray: false);
                    stringScratch = ArrayPool<byte>.Shared.Rent(pathLen);
                }

                if (!await TryReadExactAsync(stream, stringScratch.AsMemory(0, pathLen), context.CancellationToken).ConfigureAwait(false))
                {
                    return ExtensionResult<ExtensionContainerContents>.Failure(
                        $"Truncated SPAK entry table at entry {i} while reading relative path.");
                }

                string relativePath = Encoding.UTF8.GetString(stringScratch, 0, pathLen);

                if (!await TryReadExactAsync(stream, fixedFields.AsMemory(0, 18), context.CancellationToken).ConfigureAwait(false))
                {
                    return ExtensionResult<ExtensionContainerContents>.Failure(
                        $"Truncated SPAK entry table at entry {i} while reading bounds and format length.");
                }

                long offset = BinaryPrimitives.ReadInt64LittleEndian(fixedFields.AsSpan(0, 8));
                long length = BinaryPrimitives.ReadInt64LittleEndian(fixedFields.AsSpan(8, 8));
                ushort formatLen = BinaryPrimitives.ReadUInt16LittleEndian(fixedFields.AsSpan(16, 2));

                if (offset < 0 || length < 0 || (streamLength >= 0 && (offset > streamLength || length > streamLength - offset)))
                {
                    return ExtensionResult<ExtensionContainerContents>.Failure(
                        $"SPAK entry '{relativePath}' declares out-of-range bounds (offset={offset}, length={length}).");
                }

                string? formatId = null;
                if (formatLen > 0)
                {
                    if (formatLen > stringScratch.Length)
                    {
                        ArrayPool<byte>.Shared.Return(stringScratch, clearArray: false);
                        stringScratch = ArrayPool<byte>.Shared.Rent(formatLen);
                    }

                    if (!await TryReadExactAsync(stream, stringScratch.AsMemory(0, formatLen), context.CancellationToken).ConfigureAwait(false))
                    {
                        return ExtensionResult<ExtensionContainerContents>.Failure(
                            $"Truncated SPAK entry table at entry {i} while reading format identifier.");
                    }

                    formatId = Encoding.UTF8.GetString(stringScratch, 0, formatLen);
                }

                entries.Add(new ExtensionContainerEntry(relativePath, offset, length, formatId));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(stringScratch, clearArray: false);
        }

        return ExtensionResult<ExtensionContainerContents>.Success(
            new ExtensionContainerContents(ContainerFormatId, entries));
    }

    /// <summary>
    /// Builds a valid in-memory <c>SPAK</c> v1 container archive for testing and tooling.
    /// </summary>
    public static byte[] BuildSampleContainer(IReadOnlyList<(string RelativePath, byte[] Content, string FormatId)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var encodedPaths = new byte[entries.Count][];
        var encodedFormats = new byte[entries.Count][];
        long headerSize = 12;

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

        ms.Write(ContainerMagic);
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
            long contentLength = entries[i].Content?.Length ?? 0;
            BinaryPrimitives.WriteInt64LittleEndian(i64, contentLength);
            ms.Write(i64);

            BinaryPrimitives.WriteUInt16LittleEndian(u16, checked((ushort)encodedFormats[i].Length));
            ms.Write(u16);
            ms.Write(encodedFormats[i]);

            dataOffset += contentLength;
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

    public void Dispose()
    {
        _disposed = true;
    }

    private static async ValueTask<bool> TryReadExactAsync(
        Stream stream,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            int read = await stream.ReadAsync(destination.Slice(offset), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }
}
