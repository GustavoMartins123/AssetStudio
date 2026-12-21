using System;
using System.IO;

namespace AssetStudio.Avalonia.Services.SpirV;

internal enum SpirVDiagnosticSeverity
{
    Info,
    Warning,
    Error
}

internal readonly record struct SpirVDiagnostic(
    string Code,
    SpirVDiagnosticSeverity Severity,
    string Stage,
    string Message)
{
    internal string Format()
    {
        if (!string.IsNullOrWhiteSpace(Stage) && !string.IsNullOrWhiteSpace(Code))
        {
            return $"[{Stage}][{Code}] {Message}";
        }
        if (!string.IsNullOrWhiteSpace(Stage))
        {
            return $"[{Stage}] {Message}";
        }
        if (!string.IsNullOrWhiteSpace(Code))
        {
            return $"[{Code}] {Message}";
        }
        return Message;
    }
}

/// <summary>
/// Structured SPIR-V translation diagnostic helpers preserving strict fail-closed
/// <see cref="InvalidDataException"/> and <see cref="NotSupportedException"/> contracts.
/// </summary>
internal static class SpirVTranslationDiagnostics
{
    internal static SpirVDiagnostic CreateInfo(string code, string stage, string message) =>
        new(code, SpirVDiagnosticSeverity.Info, stage, message);

    internal static SpirVDiagnostic CreateWarning(string code, string stage, string message) =>
        new(code, SpirVDiagnosticSeverity.Warning, stage, message);

    internal static SpirVDiagnostic CreateError(string code, string stage, string message) =>
        new(code, SpirVDiagnosticSeverity.Error, stage, message);

    internal static InvalidDataException InvalidBytecode(
        string stage,
        string message,
        string? code = null,
        Exception? innerException = null)
    {
        string formatted = FormatMessage(stage, code, message);
        return innerException != null
            ? new InvalidDataException(formatted, innerException)
            : new InvalidDataException(formatted);
    }

    internal static InvalidDataException MissingDeclaration(
        string stage,
        string symbolOrResource,
        string? context = null)
    {
        string body = string.IsNullOrWhiteSpace(context)
            ? $"Referenced undeclared shader symbol or resource '{symbolOrResource}'."
            : $"{context} references undeclared shader symbol or resource '{symbolOrResource}'.";
        return new InvalidDataException(FormatMessage(stage, "MissingDeclaration", body));
    }

    internal static NotSupportedException UnsupportedFeature(
        string stage,
        string feature,
        string? detail = null)
    {
        string body = string.IsNullOrWhiteSpace(detail)
            ? $"Unsupported SPIR-V translation feature: {feature}."
            : $"Unsupported SPIR-V translation feature ({feature}): {detail}";
        return new NotSupportedException(FormatMessage(stage, "UnsupportedFeature", body));
    }

    internal static NotSupportedException UnsupportedOpcode(
        string stage,
        string irName,
        string opcodeDescription,
        string? detail = null)
    {
        string body = string.IsNullOrWhiteSpace(detail)
            ? $"Unsupported {irName} opcode '{opcodeDescription}'."
            : $"Unsupported {irName} opcode '{opcodeDescription}': {detail}";
        return new NotSupportedException(FormatMessage(stage, "UnsupportedOpcode", body));
    }

    internal static NotSupportedException UnsupportedStage(
        string irName,
        string stage,
        string? detail = null)
    {
        string body = string.IsNullOrWhiteSpace(detail)
            ? $"{irName}-to-SPIR-V translator does not support shader stage '{stage}'."
            : $"{irName}-to-SPIR-V translator does not support shader stage '{stage}': {detail}";
        return new NotSupportedException(FormatMessage(stage, "UnsupportedStage", body));
    }

    internal static NotSupportedException CapabilityRequired(
        string stage,
        string capabilityOrFeature,
        string? detail = null)
    {
        string body = string.IsNullOrWhiteSpace(detail)
            ? $"Target Vulkan/SPIR-V profile does not enable required capability '{capabilityOrFeature}'."
            : $"Target Vulkan/SPIR-V profile does not enable required capability '{capabilityOrFeature}': {detail}";
        return new NotSupportedException(FormatMessage(stage, "CapabilityRequired", body));
    }

    private static string FormatMessage(string stage, string? code, string message)
    {
        bool hasStage = !string.IsNullOrWhiteSpace(stage);
        bool hasCode = !string.IsNullOrWhiteSpace(code);
        if (hasStage && hasCode) return $"[{stage}][{code}] {message}";
        if (hasStage) return $"[{stage}] {message}";
        if (hasCode) return $"[{code}] {message}";
        return message;
    }
}
