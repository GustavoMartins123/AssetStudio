using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

internal enum ShaderPreparationDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Structured diagnostic entry emitted during shader preparation (e.g., optional auxiliary pass skips,
/// compatibility degradation details, or non-fatal optimization drops).
/// Kept distinct from <see cref="ShaderPreviewScene.FallbackNotes"/> so optional optimization skips
/// remain observable without altering <see cref="ShaderPreviewScene.FallbackKind"/>.
/// </summary>
internal sealed record ShaderPreparationDiagnostic(
    string Code,
    string Stage,
    string Message,
    ShaderPreparationDiagnosticSeverity Severity = ShaderPreparationDiagnosticSeverity.Warning,
    string? PassName = null);

/// <summary>
/// Collects explicit fallback notes (which upgrade <see cref="ShaderPreviewFallbackKind"/>)
/// separately from structured preparation diagnostics.
/// </summary>
internal sealed class ShaderPreparationDiagnostics
{
    private List<string>? _fallbackNotes;
    private List<ShaderPreparationDiagnostic>? _entries;
    private List<ShaderVariantDiagnosticReport>? _variantReports;
    private List<ShaderVariantIncompatibility>? _incompatibilities;

    internal bool HasFallbackNotes => _fallbackNotes is { Count: > 0 };
    internal bool HasVariantDiagnostics => _variantReports is { Count: > 0 };
    internal bool HasIncompatibilities => _incompatibilities is { Count: > 0 };

    internal void RecordFallbackNote(string note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return;
        }
        _fallbackNotes ??= new List<string>(2);
        for (int i = 0; i < _fallbackNotes.Count; i++)
        {
            if (string.Equals(_fallbackNotes[i], note, StringComparison.Ordinal))
            {
                return;
            }
        }
        _fallbackNotes.Add(note);
    }

    internal void RecordDiagnostic(
        string code,
        string stage,
        string message,
        ShaderPreparationDiagnosticSeverity severity = ShaderPreparationDiagnosticSeverity.Warning,
        string? passName = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }
        _entries ??= new List<ShaderPreparationDiagnostic>(2);
        _entries.Add(new ShaderPreparationDiagnostic(code, stage, message, severity, passName));
    }

    internal void RecordVariantReport(ShaderVariantDiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        _variantReports ??= new List<ShaderVariantDiagnosticReport>(2);
        _variantReports.Add(report);
    }

    internal void RecordIncompatibility(ShaderVariantIncompatibility incompatibility)
    {
        ArgumentNullException.ThrowIfNull(incompatibility);
        _incompatibilities ??= new List<ShaderVariantIncompatibility>(2);
        _incompatibilities.Add(incompatibility);
    }

    internal string[] ToFallbackNotesArray() =>
        _fallbackNotes is { Count: > 0 } ? _fallbackNotes.ToArray() : Array.Empty<string>();

    internal ShaderPreparationDiagnostic[] ToDiagnosticsArray() =>
        _entries is { Count: > 0 } ? _entries.ToArray() : Array.Empty<ShaderPreparationDiagnostic>();

    internal ShaderVariantDiagnosticReport[] ToVariantDiagnosticsArray() =>
        _variantReports is { Count: > 0 } ? _variantReports.ToArray() : Array.Empty<ShaderVariantDiagnosticReport>();

    internal ShaderVariantIncompatibility[] ToIncompatibilitiesArray() =>
        _incompatibilities is { Count: > 0 } ? _incompatibilities.ToArray() : Array.Empty<ShaderVariantIncompatibility>();
}
