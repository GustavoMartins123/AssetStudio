#nullable enable
using System;

namespace AssetStudio.CLI;

internal static class CliDiagnosticFormatting
{
    internal static int MapToRunnerExitCode(AssetOutcomeKind outcome) => outcome switch
    {
        AssetOutcomeKind.Succeeded => CliRunner.ExitSuccess,
        AssetOutcomeKind.Skipped => CliRunner.ExitSuccess,
        AssetOutcomeKind.Partial => CliRunner.ExitPartialFailure,
        AssetOutcomeKind.Canceled => CliRunner.ExitCancelled,
        AssetOutcomeKind.UnsupportedFormat => CliRunner.ExitRuntimeError,
        AssetOutcomeKind.MissingDependency => CliRunner.ExitRuntimeError,
        AssetOutcomeKind.UnavailableResource => CliRunner.ExitRuntimeError,
        AssetOutcomeKind.InvalidData => CliRunner.ExitRuntimeError,
        AssetOutcomeKind.ProcessingFailed => CliRunner.ExitRuntimeError,
        AssetOutcomeKind.DeviceFailed => CliRunner.ExitRuntimeError,
        AssetOutcomeKind.IoFailed => CliRunner.ExitRuntimeError,
        AssetOutcomeKind.RecoveryFailed => CliRunner.ExitRuntimeError,
        _ => CliRunner.ExitRuntimeError
    };

    internal static CliExitCode MapToAutomationExitCode(AssetOutcomeKind outcome) => outcome switch
    {
        AssetOutcomeKind.Succeeded => CliExitCode.Success,
        AssetOutcomeKind.Skipped => CliExitCode.Success,
        AssetOutcomeKind.Partial => CliExitCode.PartialFailure,
        AssetOutcomeKind.Canceled => CliExitCode.Cancelled,
        AssetOutcomeKind.UnsupportedFormat => CliExitCode.RuntimeError,
        AssetOutcomeKind.MissingDependency => CliExitCode.RuntimeError,
        AssetOutcomeKind.UnavailableResource => CliExitCode.RuntimeError,
        AssetOutcomeKind.InvalidData => CliExitCode.RuntimeError,
        AssetOutcomeKind.ProcessingFailed => CliExitCode.RuntimeError,
        AssetOutcomeKind.DeviceFailed => CliExitCode.RuntimeError,
        AssetOutcomeKind.IoFailed => CliExitCode.RuntimeError,
        AssetOutcomeKind.RecoveryFailed => CliExitCode.RuntimeError,
        _ => CliExitCode.RuntimeError
    };

    internal static string FormatError(
        Exception ex,
        AssetOperationStage stage = AssetOperationStage.Read,
        string? prefix = null)
    {
        ArgumentNullException.ThrowIfNull(ex);

        ClassifiedExceptionDiagnostic classified = DiagnosticExceptionClassifier.Classify(ex, stage);
        string summary = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
        string formatted = $"[{classified.Code}] {summary}";

        if (string.IsNullOrWhiteSpace(prefix))
        {
            return formatted;
        }

        string trimmedPrefix = prefix.TrimEnd();
        return trimmedPrefix.EndsWith(':')
            ? $"{trimmedPrefix} {formatted}"
            : $"{trimmedPrefix}: {formatted}";
    }
}
