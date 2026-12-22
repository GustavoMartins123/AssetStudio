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
        var classified = DiagnosticExceptionClassifier.Classify(
            error,
            stage: defaultStage,
            filePath: filePath,
            pathId: objectPathId,
            assetType: assetType?.ToString());

        string code = classified.Code;
        AssetOperationStage stage = classified.Stage;
        string message = classified.Message;

        if (AssetLimitViolation.TryExtract(error, out _, out _, out var limitPath, out var limitOffset))
        {
            return new AssetDiagnostic(
                code,
                stage,
                classified.Severity,
                error.Message,
                FilePath: limitPath ?? filePath,
                ObjectPathId: objectPathId,
                AssetType: assetType,
                EngineVersion: engineVersion,
                ByteOffset: limitOffset ?? byteOffset);
        }

        // Preserve existing load diagnostic codes for callers expecting AS_READ_FAILED on missing files
        // or stage-specific fallbacks on generic InvalidDataException/FormatException payloads.
        if (error is FileNotFoundException or DirectoryNotFoundException
            && defaultStage == AssetOperationStage.Read)
        {
            code = AssetDiagnosticCode.ReadFailed;
        }
        else if (error is InvalidDataException or FormatException
            && code == AssetDiagnosticCode.InvalidData)
        {
            code = defaultStage == AssetOperationStage.Decoding
                ? AssetDiagnosticCode.DecodeFailed
                : AssetDiagnosticCode.ReadFailed;
        }

        return new AssetDiagnostic(
            code,
            stage,
            classified.Severity,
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
