#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using AssetStudio.Extensions;

namespace AssetStudio;

/// <summary>
/// Additive adapters translating between core <see cref="AssetDiagnostic"/>,
/// extension SDK <see cref="ExtensionDiagnostic"/>, and <see cref="ExportDiagnostic"/> contracts
/// without altering external SDK or ExportReport JSON schemas.
/// </summary>
public static class DiagnosticContractAdapters
{
    public static AssetOutcomeKind ToOutcomeKind(this ExtensionOperationStatus status) => status switch
    {
        ExtensionOperationStatus.Succeeded => AssetOutcomeKind.Succeeded,
        ExtensionOperationStatus.SucceededWithWarnings => AssetOutcomeKind.Partial,
        ExtensionOperationStatus.Unsupported => AssetOutcomeKind.UnsupportedFormat,
        ExtensionOperationStatus.Cancelled => AssetOutcomeKind.Canceled,
        ExtensionOperationStatus.TimedOut => AssetOutcomeKind.UnavailableResource,
        ExtensionOperationStatus.Failed => AssetOutcomeKind.ProcessingFailed,
        ExtensionOperationStatus.Faulted => AssetOutcomeKind.ProcessingFailed,
        _ => AssetOutcomeKind.ProcessingFailed
    };

    public static AssetDiagnostic ToAssetDiagnostic(
        this ExtensionDiagnostic diagnostic,
        AssetOperationStage stage = AssetOperationStage.Decoding)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var code = string.IsNullOrWhiteSpace(diagnostic.Code)
            ? AssetDiagnosticCode.DecodeFailed
            : diagnostic.Code;
        var baseMessage = string.IsNullOrWhiteSpace(diagnostic.Message)
            ? code
            : diagnostic.Message.Trim();
        var message = baseMessage;
        if (!string.IsNullOrWhiteSpace(diagnostic.SourceExtensionId)
            && !message.Contains(diagnostic.SourceExtensionId, StringComparison.Ordinal))
        {
            message = $"[{diagnostic.SourceExtensionId}] {message}";
        }
        if (!string.IsNullOrWhiteSpace(diagnostic.Detail)
            && !message.Contains(diagnostic.Detail, StringComparison.Ordinal))
        {
            message = $"{message} | Detail: {diagnostic.Detail.Trim()}";
        }

        return new AssetDiagnostic(
            code,
            stage,
            MapToAssetSeverity(diagnostic.Severity),
            message);
    }

    public static ExtensionDiagnostic ToExtensionDiagnostic(this AssetDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var details = new List<string>(6)
        {
            $"Stage={diagnostic.Stage}"
        };
        if (!string.IsNullOrWhiteSpace(diagnostic.FilePath))
        {
            details.Add($"FilePath={diagnostic.FilePath}");
        }
        if (diagnostic.ObjectPathId.HasValue)
        {
            details.Add($"PathID={diagnostic.ObjectPathId.Value.ToString(CultureInfo.InvariantCulture)}");
        }
        if (diagnostic.AssetType.HasValue)
        {
            details.Add($"AssetType={diagnostic.AssetType.Value}");
        }
        if (!string.IsNullOrWhiteSpace(diagnostic.EngineVersion))
        {
            details.Add($"EngineVersion={diagnostic.EngineVersion}");
        }
        if (diagnostic.ByteOffset.HasValue)
        {
            details.Add($"ByteOffset={diagnostic.ByteOffset.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        return new ExtensionDiagnostic(
            diagnostic.Code,
            MapToExtensionSeverity(diagnostic.Severity),
            diagnostic.Message,
            SourceExtensionId: null,
            Detail: string.Join("; ", details));
    }

    public static AssetOutcomeKind ToOutcomeKind(this ExportOutcomeStatus status) => status switch
    {
        ExportOutcomeStatus.Completed => AssetOutcomeKind.Succeeded,
        ExportOutcomeStatus.Partial => AssetOutcomeKind.Partial,
        ExportOutcomeStatus.Failed => AssetOutcomeKind.ProcessingFailed,
        ExportOutcomeStatus.Cancelled => AssetOutcomeKind.Canceled,
        _ => AssetOutcomeKind.ProcessingFailed
    };

    public static AssetOutcomeKind ToOutcomeKind(this ExportItemOutcome outcome) => outcome switch
    {
        ExportItemOutcome.Exported => AssetOutcomeKind.Succeeded,
        ExportItemOutcome.Skipped => AssetOutcomeKind.Skipped,
        ExportItemOutcome.Partial => AssetOutcomeKind.Partial,
        ExportItemOutcome.Failed => AssetOutcomeKind.ProcessingFailed,
        ExportItemOutcome.Cancelled => AssetOutcomeKind.Canceled,
        _ => AssetOutcomeKind.ProcessingFailed
    };

    public static AssetDiagnostic ToAssetDiagnostic(
        this ExportDiagnostic diagnostic,
        AssetOperationStage stage = AssetOperationStage.Export)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var code = string.IsNullOrWhiteSpace(diagnostic.Code)
            ? diagnostic.Outcome == ExportItemOutcome.Cancelled
                ? AssetDiagnosticCode.OperationCanceled
                : diagnostic.Outcome == ExportItemOutcome.Skipped
                    ? AssetDiagnosticCode.Skipped
                    : AssetDiagnosticCode.DecodeFailed
            : diagnostic.Code;

        ClassIDType? assetType = !string.IsNullOrWhiteSpace(diagnostic.AssetType)
            && Enum.TryParse<ClassIDType>(diagnostic.AssetType, ignoreCase: true, out var parsedType)
            && Enum.IsDefined(parsedType)
                ? parsedType
                : null;

        var message = string.IsNullOrWhiteSpace(diagnostic.Message)
            ? code
            : diagnostic.Message.Trim();
        if (!string.IsNullOrWhiteSpace(diagnostic.FieldOrResource)
            && !message.Contains(diagnostic.FieldOrResource, StringComparison.Ordinal))
        {
            message = $"{message} ({diagnostic.FieldOrResource})";
        }

        return new AssetDiagnostic(
            code,
            stage,
            MapToAssetSeverity(diagnostic.Severity),
            message,
            FilePath: string.IsNullOrWhiteSpace(diagnostic.SourceFile) ? null : diagnostic.SourceFile,
            ObjectPathId: diagnostic.PathId != 0 ? diagnostic.PathId : null,
            AssetType: assetType);
    }

    public static ExportDiagnostic ToExportDiagnostic(
        this AssetDiagnostic diagnostic,
        string? assetName = null,
        string? assetType = null,
        string? outputPath = null)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        ExportItemOutcome outcome;
        if (string.Equals(diagnostic.Code, AssetDiagnosticCode.OperationCanceled, StringComparison.OrdinalIgnoreCase))
        {
            outcome = ExportItemOutcome.Cancelled;
        }
        else if (string.Equals(diagnostic.Code, AssetDiagnosticCode.Skipped, StringComparison.OrdinalIgnoreCase))
        {
            outcome = ExportItemOutcome.Skipped;
        }
        else
        {
            outcome = diagnostic.Severity switch
            {
                AssetDiagnosticSeverity.Error => ExportItemOutcome.Failed,
                AssetDiagnosticSeverity.Warning => ExportItemOutcome.Partial,
                _ => ExportItemOutcome.Exported
            };
        }

        return new ExportDiagnostic
        {
            Severity = MapToExportSeverity(diagnostic.Severity),
            Outcome = outcome,
            Code = diagnostic.Code,
            AssetName = assetName ?? string.Empty,
            AssetType = assetType ?? diagnostic.AssetType?.ToString() ?? string.Empty,
            SourceFile = diagnostic.FilePath ?? string.Empty,
            PathId = diagnostic.ObjectPathId ?? 0,
            FieldOrResource = outputPath ?? string.Empty,
            Message = diagnostic.Message
        };
    }

    public static ExportDiagnostic CreateExportDiagnostic(
        Exception ex,
        AssetOperationStage stage = AssetOperationStage.Export,
        string? contextMessage = null,
        string? sourcePath = null,
        long? pathId = null,
        string? assetName = null,
        string? assetType = null,
        string? outputPath = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var classified = DiagnosticExceptionClassifier.Classify(
            ex,
            stage: stage,
            contextMessage: contextMessage,
            filePath: sourcePath,
            pathId: pathId,
            assetType: assetType);

        var summary = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
        var message = string.IsNullOrWhiteSpace(contextMessage)
            ? summary
            : $"{contextMessage.Trim()}: {summary}";

        var outcome = classified.OutcomeKind switch
        {
            AssetOutcomeKind.Canceled => ExportItemOutcome.Cancelled,
            AssetOutcomeKind.Skipped => ExportItemOutcome.Skipped,
            _ => ExportItemOutcome.Failed
        };

        return new ExportDiagnostic
        {
            Severity = MapToExportSeverity(classified.Severity),
            Outcome = outcome,
            Code = classified.Code,
            AssetName = assetName ?? string.Empty,
            AssetType = assetType ?? string.Empty,
            SourceFile = sourcePath ?? string.Empty,
            PathId = pathId ?? 0,
            FieldOrResource = outputPath ?? string.Empty,
            Message = message
        };
    }

    private static AssetDiagnosticSeverity MapToAssetSeverity(ExtensionDiagnosticSeverity severity) => severity switch
    {
        ExtensionDiagnosticSeverity.Info => AssetDiagnosticSeverity.Info,
        ExtensionDiagnosticSeverity.Warning => AssetDiagnosticSeverity.Warning,
        _ => AssetDiagnosticSeverity.Error
    };

    private static ExtensionDiagnosticSeverity MapToExtensionSeverity(AssetDiagnosticSeverity severity) => severity switch
    {
        AssetDiagnosticSeverity.Info => ExtensionDiagnosticSeverity.Info,
        AssetDiagnosticSeverity.Warning => ExtensionDiagnosticSeverity.Warning,
        _ => ExtensionDiagnosticSeverity.Error
    };

    private static AssetDiagnosticSeverity MapToAssetSeverity(ExportDiagnosticSeverity severity) => severity switch
    {
        ExportDiagnosticSeverity.Info => AssetDiagnosticSeverity.Info,
        ExportDiagnosticSeverity.Warning => AssetDiagnosticSeverity.Warning,
        _ => AssetDiagnosticSeverity.Error
    };

    private static ExportDiagnosticSeverity MapToExportSeverity(AssetDiagnosticSeverity severity) => severity switch
    {
        AssetDiagnosticSeverity.Info => ExportDiagnosticSeverity.Info,
        AssetDiagnosticSeverity.Warning => ExportDiagnosticSeverity.Warning,
        _ => ExportDiagnosticSeverity.Error
    };
}
