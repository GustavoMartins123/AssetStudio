using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Security;

namespace AssetStudio;

internal static class AssetLoadDiagnostics
{
    internal static AssetDiagnostic FromException(
        Exception error,
        string? filePath,
        AssetOperationStage defaultStage,
        long? objectPathId = null,
        ClassIDType? assetType = null,
        string? engineVersion = null,
        long? byteOffset = null)
    {
        if (AssetLimitViolation.TryExtract(error, out var limitCode, out var limitStage, out var limitPath, out var limitOffset))
        {
            return new AssetDiagnostic(
                limitCode,
                limitStage,
                AssetDiagnosticSeverity.Error,
                error.Message,
                FilePath: limitPath ?? filePath,
                ObjectPathId: objectPathId,
                AssetType: assetType,
                EngineVersion: engineVersion,
                ByteOffset: limitOffset ?? byteOffset);
        }

        if (error is OperationCanceledException)
        {
            return new AssetDiagnostic(
                AssetDiagnosticCode.OperationCanceled,
                defaultStage,
                AssetDiagnosticSeverity.Info,
                string.IsNullOrWhiteSpace(error.Message) ? "Operation was canceled." : error.Message,
                FilePath: filePath,
                ObjectPathId: objectPathId,
                AssetType: assetType,
                EngineVersion: engineVersion,
                ByteOffset: byteOffset);
        }

        string code;
        AssetOperationStage stage = defaultStage;
        string message = string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message;

        if (error is NotSupportedException)
        {
            code = message.Contains("version", StringComparison.OrdinalIgnoreCase)
                && !message.Contains("UnityArchive", StringComparison.OrdinalIgnoreCase)
                ? AssetDiagnosticCode.VersionIncompatible
                : AssetDiagnosticCode.FormatUnsupported;
        }
        else if (error is EndOfStreamException)
        {
            code = AssetDiagnosticCode.ReadTruncated;
        }
        else if (error is IOException)
        {
            if (message.Contains("Unsupported compression", StringComparison.OrdinalIgnoreCase))
            {
                code = AssetDiagnosticCode.FormatUnsupported;
                stage = AssetOperationStage.Decompression;
            }
            else if (defaultStage == AssetOperationStage.Decompression
                || message.Contains("decompression", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Lz4", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Zstd", StringComparison.OrdinalIgnoreCase)
                || message.Contains("LZMA", StringComparison.OrdinalIgnoreCase))
            {
                code = AssetDiagnosticCode.DecompressCorrupt;
                stage = AssetOperationStage.Decompression;
            }
            else
            {
                code = AssetDiagnosticCode.ReadFailed;
            }
        }
        else if (error is InvalidDataException)
        {
            if (message.Contains("TypeTree", StringComparison.OrdinalIgnoreCase)
                && message.Contains("depth", StringComparison.OrdinalIgnoreCase))
            {
                code = AssetDiagnosticCode.TypeTreeDepthExceeded;
                stage = AssetOperationStage.Decoding;
            }
            else if (message.Contains("TypeTree", StringComparison.OrdinalIgnoreCase)
                && (message.Contains("missing", StringComparison.OrdinalIgnoreCase) || message.Contains("empty", StringComparison.OrdinalIgnoreCase)))
            {
                code = AssetDiagnosticCode.TypeTreeMissing;
                stage = AssetOperationStage.Decoding;
            }
            else if ((message.Contains("limit", StringComparison.OrdinalIgnoreCase) || message.Contains("expansion", StringComparison.OrdinalIgnoreCase))
                && (defaultStage == AssetOperationStage.Decompression
                    || message.Contains("LZ4", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("Zstd", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("LZMA", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("decompressed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("uncompressed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("blocks info", StringComparison.OrdinalIgnoreCase)))
            {
                code = AssetDiagnosticCode.DecompressLimitExceeded;
                stage = AssetOperationStage.Decompression;
            }
            else if (message.Contains("range", StringComparison.OrdinalIgnoreCase)
                || message.Contains("bounds", StringComparison.OrdinalIgnoreCase)
                || message.Contains("offset", StringComparison.OrdinalIgnoreCase))
            {
                code = AssetDiagnosticCode.ObjectBoundsExceeded;
            }
            else
            {
                code = defaultStage == AssetOperationStage.Decompression
                    ? AssetDiagnosticCode.DecompressCorrupt
                    : defaultStage == AssetOperationStage.Decoding
                        ? AssetDiagnosticCode.DecodeFailed
                        : AssetDiagnosticCode.ReadFailed;
            }
        }
        else
        {
            code = defaultStage == AssetOperationStage.Decoding
                ? AssetDiagnosticCode.DecodeFailed
                : AssetDiagnosticCode.ReadFailed;
        }

        return new AssetDiagnostic(
            code,
            stage,
            AssetDiagnosticSeverity.Error,
            message,
            FilePath: filePath,
            ObjectPathId: objectPathId,
            AssetType: assetType,
            EngineVersion: engineVersion,
            ByteOffset: byteOffset);
    }

    internal static AssetOperationResult<int> Complete(LoadContext context)
    {
        var diags = context.Diagnostics.ToArray();
        int loadedCount = context.LoadedAssetsFiles.Count + Volatile.Read(ref context.LoadedTypeTreeArchivesCount);
        var errorDiags = diags.Where(static d => d.Severity == AssetDiagnosticSeverity.Error).ToArray();

        if (errorDiags.Length == 0)
        {
            return AssetOperationResult<int>.Succeeded(loadedCount, diags);
        }

        if (loadedCount > 0)
        {
            return AssetOperationResult<int>.Partial(loadedCount, diags);
        }

        if (errorDiags.All(static d => d.Code == AssetDiagnosticCode.FormatUnsupported || d.Code == AssetDiagnosticCode.VersionIncompatible))
        {
            return AssetOperationResult<int>.UnsupportedFormat(diags, value: 0);
        }

        return AssetOperationResult<int>.Failed(diags, value: 0);
    }
}
