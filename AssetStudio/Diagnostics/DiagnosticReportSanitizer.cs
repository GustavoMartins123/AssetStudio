#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AssetStudio.Performance;

namespace AssetStudio.Diagnostics;

/// <summary>
/// Options controlling how diagnostic text, file paths, host identifiers, and secret values are sanitized.
/// </summary>
public sealed class DiagnosticSanitizationOptions
{
    public const int MinimumTokenLength = 3;

    public bool RedactAbsolutePaths { get; init; } = true;
    public bool RedactPersonalNames { get; init; } = true;
    public bool RedactMachineName { get; init; } = true;
    public bool RedactSecrets { get; init; } = true;
    public string? ProjectRootPath { get; init; }
    public IReadOnlyList<string>? ExtraSensitiveTokens { get; init; }
    public IReadOnlyList<string>? PersonalNames { get; init; } = DiagnosticReportSanitizer.GetCurrentPersonalNames();
    public string? MachineName { get; init; } = Environment.MachineName;

    public bool HasAnyRedactionEnabled =>
        RedactAbsolutePaths
        || RedactPersonalNames
        || RedactMachineName
        || RedactSecrets
        || !string.IsNullOrWhiteSpace(ProjectRootPath)
        || (ExtraSensitiveTokens is { Count: > 0 });

    public bool IsFullySanitized => RedactAbsolutePaths && RedactSecrets;

    public static DiagnosticSanitizationOptions CreateDefault(
        string? projectRootPath = null,
        IReadOnlyList<string>? extraSensitiveTokens = null)
    {
        return new DiagnosticSanitizationOptions
        {
            RedactAbsolutePaths = true,
            RedactPersonalNames = true,
            RedactMachineName = true,
            RedactSecrets = true,
            ProjectRootPath = projectRootPath,
            ExtraSensitiveTokens = extraSensitiveTokens,
            PersonalNames = DiagnosticReportSanitizer.GetCurrentPersonalNames(),
            MachineName = Environment.MachineName
        };
    }

    public static DiagnosticSanitizationOptions CreateWithLocalPaths(
        bool redactSecrets = true,
        string? projectRootPath = null,
        IReadOnlyList<string>? extraSensitiveTokens = null)
    {
        return new DiagnosticSanitizationOptions
        {
            RedactAbsolutePaths = false,
            RedactPersonalNames = false,
            RedactMachineName = false,
            RedactSecrets = redactSecrets,
            ProjectRootPath = projectRootPath,
            ExtraSensitiveTokens = extraSensitiveTokens,
            PersonalNames = Array.Empty<string>(),
            MachineName = string.Empty
        };
    }

    public static DiagnosticSanitizationOptions CreateUnsanitized()
    {
        return new DiagnosticSanitizationOptions
        {
            RedactAbsolutePaths = false,
            RedactPersonalNames = false,
            RedactMachineName = false,
            RedactSecrets = false,
            ProjectRootPath = null,
            ExtraSensitiveTokens = null,
            PersonalNames = Array.Empty<string>(),
            MachineName = string.Empty
        };
    }
}

public sealed record SanitizedDiagnosticErrorEntry(
    DateTimeOffset? TimestampUtc,
    string Source,
    string Severity,
    string Message,
    string? Details = null);

public sealed record SanitizedOperationDiagnosticEntry(
    string Code,
    string Stage,
    string Severity,
    string Message,
    string? FilePath = null,
    long? ObjectPathId = null,
    string? AssetType = null,
    string? EngineVersion = null,
    long? ByteOffset = null);

public sealed record SanitizedUnreadableFileEntry(
    string FilePath,
    string Reason,
    string? Code = null,
    string? Details = null);

public sealed record SanitizedPluginSummaryEntry(
    string PluginId,
    string Name,
    string Version,
    string Origin,
    string Status,
    bool IsEnabled,
    string? LastFaultCode = null,
    string? LastFaultMessage = null);

public sealed record DiagnosticReportSummaryCounts(
    int ErrorCount,
    int OmittedErrorCount,
    int OperationDiagnosticCount,
    int UnreadableFileCount,
    int PluginCount,
    int ActiveSettingCount,
    int RedactionCount);

/// <summary>
/// Immutable, JSON-serializable diagnostic report carrying environment metadata, active non-sensitive settings,
/// logged errors, operation diagnostics, unreadable files, and plugin summaries.
/// </summary>
public sealed record SanitizedDiagnosticReport
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public DateTimeOffset GeneratedUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool IsSanitized { get; init; } = true;
    public string AppVersion { get; init; } = string.Empty;
    public string OperatingSystem { get; init; } = string.Empty;
    public string Architecture { get; init; } = string.Empty;
    public string Runtime { get; init; } = string.Empty;
    public string? SourceLogFile { get; init; }
    public IReadOnlyDictionary<string, string> ActiveSettings { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyList<SanitizedDiagnosticErrorEntry> ErrorEntries { get; init; } = Array.Empty<SanitizedDiagnosticErrorEntry>();
    public IReadOnlyList<SanitizedOperationDiagnosticEntry> OperationDiagnostics { get; init; } = Array.Empty<SanitizedOperationDiagnosticEntry>();
    public IReadOnlyList<SanitizedUnreadableFileEntry> UnreadableFiles { get; init; } = Array.Empty<SanitizedUnreadableFileEntry>();
    public IReadOnlyList<SanitizedPluginSummaryEntry> PluginSummaries { get; init; } = Array.Empty<SanitizedPluginSummaryEntry>();
    public DiagnosticReportSummaryCounts SummaryCounts { get; init; } = new(0, 0, 0, 0, 0, 0, 0);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PerformanceRegressionReport? PerformanceMetrics { get; init; }

    public string ToJson(bool indented = true)
    {
        return JsonSerializer.Serialize(this, indented ? IndentedJsonOptions : CompactJsonOptions);
    }

    public static SanitizedDiagnosticReport? FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<SanitizedDiagnosticReport>(json, IndentedJsonOptions);
    }

    public string ToText()
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("AssetStudio Diagnostic Report");
        sb.Append("Schema Version: ").AppendLine(SchemaVersion.ToString(CultureInfo.InvariantCulture));
        sb.Append("Generated (UTC): ").AppendLine(GeneratedUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        sb.Append("Sanitized: ").AppendLine(IsSanitized ? "Yes" : "No (local paths included)");
        sb.Append("App Version: ").AppendLine(AppVersion);
        sb.Append("Operating System: ").Append(OperatingSystem).Append(" (").Append(Architecture).AppendLine(")");
        sb.Append("Runtime: ").AppendLine(Runtime);
        if (!string.IsNullOrWhiteSpace(SourceLogFile))
        {
            sb.Append("Source Log: ").AppendLine(SourceLogFile);
        }

        sb.AppendLine();
        sb.AppendLine("Summary");
        sb.AppendLine(new string('-', 40));
        sb.Append("Errors: ").Append(SummaryCounts.ErrorCount.ToString(CultureInfo.InvariantCulture));
        if (SummaryCounts.OmittedErrorCount > 0)
        {
            sb.Append(" (").Append(SummaryCounts.OmittedErrorCount.ToString(CultureInfo.InvariantCulture)).Append(" omitted)");
        }
        sb.AppendLine();
        sb.Append("Operation Diagnostics: ").AppendLine(SummaryCounts.OperationDiagnosticCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("Unreadable Files: ").AppendLine(SummaryCounts.UnreadableFileCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("Plugins: ").AppendLine(SummaryCounts.PluginCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("Active Settings: ").AppendLine(SummaryCounts.ActiveSettingCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("Redactions Applied: ").AppendLine(SummaryCounts.RedactionCount.ToString(CultureInfo.InvariantCulture));

        if (ActiveSettings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Active Settings");
            sb.AppendLine(new string('-', 40));
            foreach (var kvp in ActiveSettings.OrderBy(static k => k.Key, StringComparer.Ordinal))
            {
                sb.Append("  ").Append(kvp.Key).Append(": ").AppendLine(kvp.Value);
            }
        }

        if (ErrorEntries.Count > 0)
        {
            sb.AppendLine();
            sb.Append("Errors (").Append(ErrorEntries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            sb.AppendLine(new string('-', 40));
            for (int i = 0; i < ErrorEntries.Count; i++)
            {
                var entry = ErrorEntries[i];
                sb.Append('[').Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append("] ");
                if (entry.TimestampUtc.HasValue)
                {
                    sb.Append(entry.TimestampUtc.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)).Append(' ');
                }
                sb.Append('[').Append(entry.Severity).Append("] ");
                if (!string.IsNullOrWhiteSpace(entry.Source))
                {
                    sb.Append(entry.Source).Append(": ");
                }
                sb.AppendLine(entry.Message);
                if (!string.IsNullOrWhiteSpace(entry.Details)
                    && !string.Equals(entry.Details.Trim(), entry.Message.Trim(), StringComparison.Ordinal))
                {
                    sb.AppendLine(entry.Details);
                }
                if (i < ErrorEntries.Count - 1)
                {
                    sb.AppendLine();
                }
            }

            if (SummaryCounts.OmittedErrorCount > 0)
            {
                sb.AppendLine();
                sb.Append(SummaryCounts.OmittedErrorCount.ToString(CultureInfo.InvariantCulture))
                    .AppendLine(SummaryCounts.OmittedErrorCount == 1
                        ? " additional error entry was omitted."
                        : " additional error entries were omitted.");
            }
        }

        if (OperationDiagnostics.Count > 0)
        {
            sb.AppendLine();
            sb.Append("Operation Diagnostics (").Append(OperationDiagnostics.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            sb.AppendLine(new string('-', 40));
            for (int i = 0; i < OperationDiagnostics.Count; i++)
            {
                var diag = OperationDiagnostics[i];
                sb.Append("  [").Append(diag.Severity).Append("] ").Append(diag.Code)
                    .Append(" (").Append(diag.Stage).Append("): ").Append(diag.Message);
                if (!string.IsNullOrWhiteSpace(diag.FilePath))
                {
                    sb.Append(" | File: ").Append(diag.FilePath);
                }
                if (diag.ObjectPathId.HasValue)
                {
                    sb.Append(" | PathID: ").Append(diag.ObjectPathId.Value.ToString(CultureInfo.InvariantCulture));
                }
                if (!string.IsNullOrWhiteSpace(diag.AssetType))
                {
                    sb.Append(" | Type: ").Append(diag.AssetType);
                }
                if (diag.ByteOffset.HasValue)
                {
                    sb.Append(" | Offset: 0x").Append(diag.ByteOffset.Value.ToString("X", CultureInfo.InvariantCulture));
                }
                sb.AppendLine();
            }
        }

        if (UnreadableFiles.Count > 0)
        {
            sb.AppendLine();
            sb.Append("Unreadable Files (").Append(UnreadableFiles.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            sb.AppendLine(new string('-', 40));
            for (int i = 0; i < UnreadableFiles.Count; i++)
            {
                var item = UnreadableFiles[i];
                sb.Append("  ").Append(item.FilePath).Append(" — ").Append(item.Reason);
                if (!string.IsNullOrWhiteSpace(item.Code))
                {
                    sb.Append(" [").Append(item.Code).Append(']');
                }
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(item.Details))
                {
                    sb.Append("    ").AppendLine(item.Details);
                }
            }
        }

        if (PluginSummaries.Count > 0)
        {
            sb.AppendLine();
            sb.Append("Plugins (").Append(PluginSummaries.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            sb.AppendLine(new string('-', 40));
            for (int i = 0; i < PluginSummaries.Count; i++)
            {
                var plugin = PluginSummaries[i];
                sb.Append("  ").Append(plugin.PluginId).Append(" v").Append(plugin.Version)
                    .Append(" [").Append(plugin.Status).Append("] origin=").Append(plugin.Origin)
                    .Append(" enabled=").AppendLine(plugin.IsEnabled ? "true" : "false");
                if (!string.IsNullOrWhiteSpace(plugin.LastFaultMessage))
                {
                    sb.Append("    fault: ");
                    if (!string.IsNullOrWhiteSpace(plugin.LastFaultCode))
                    {
                        sb.Append('[').Append(plugin.LastFaultCode).Append("] ");
                    }
                    sb.AppendLine(plugin.LastFaultMessage);
                }
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// Headless text and path sanitizer that redacts local machine paths, personal user names,
/// hostnames, custom sensitive tokens, and secret/key assignments while keeping actionable diagnostic details.
/// </summary>
public static class DiagnosticReportSanitizer
{
    public const string PathPlaceholder = "<PATH>";
    public const string ProjectRootPlaceholder = "<PROJECT_ROOT>";
    public const string UserPlaceholder = "<user>";
    public const string MachinePlaceholder = "<machine>";
    public const string SecretPlaceholder = "<REDACTED>";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private const string SensitiveKeyPattern =
        @"(?:decryption[_-]?key|passphrase|xor[_-]?key|aes[_-]?key|key[_-]?hex|password|passwd|api[_-]?key|access[_-]?token|auth[_-]?token|refresh[_-]?token|client[_-]?secret|private[_-]?key|token|secret)";

    private static readonly Regex AuthorizationHeaderRegex = new(
        @"(?<prefix>\bAuthorization\s*[:=]\s*(?:Bearer|Basic|Token)\s+)(?<val>""[^""\r\n]*""|'[^'\r\n]*'|[^\s""',;}\])]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex StandaloneBearerRegex = new(
        @"(?<prefix>\bBearer\s+)(?<val>(?!<REDACTED>)[A-Za-z0-9\-._~+/=]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex QuotedSecretAssignmentRegex = new(
        @"(?<q>[""'])(?<key>" + SensitiveKeyPattern + @")\k<q>(?<sep>\s*:\s*)(?<val>""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*'|[^\s,}\]\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex UnquotedSecretAssignmentRegex = new(
        @"(?<![A-Za-z0-9_])(?<key>" + SensitiveKeyPattern + @")(?<sep>\s*[:=]\s*)(?<val>""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*'|[^\s""',;}\])\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex CliSecretFlagRegex = new(
        @"(?<prefix>(?<!\S)--(?:decryption-key|passphrase|xor-key|aes-key|key-hex|password|api-key|access-token|auth-token|client-secret|private-key|token|secret)\s+)(?<val>""[^""\r\n]*""|'[^'\r\n]*'|(?!-)[^\s""'\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex SensitiveKeyNameOnlyRegex = new(
        @"^" + SensitiveKeyPattern + @"$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    public static IReadOnlyList<string> GetCurrentPersonalNames()
    {
        var names = new List<string>(2);
        AddPersonalName(names, Environment.UserName);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            AddPersonalName(names, Path.GetFileName(profile.TrimEnd('\\', '/')));
        }

        return names;
    }

    public static bool IsSensitiveKeyName(string? keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return false;
        }

        return SensitiveKeyNameOnlyRegex.IsMatch(keyName.Trim());
    }

    public static string SanitizeText(string? text, DiagnosticSanitizationOptions? options = null)
    {
        return SanitizeText(text, options, out _);
    }

    public static string SanitizeText(string? text, DiagnosticSanitizationOptions? options, out int redactionCount)
    {
        redactionCount = 0;
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var effectiveOptions = options ?? DiagnosticSanitizationOptions.CreateDefault();
        if (!effectiveOptions.HasAnyRedactionEnabled)
        {
            return text;
        }

        string current = text;

        if (effectiveOptions.RedactSecrets)
        {
            current = RedactSecretsInText(current, ref redactionCount);
        }

        if (effectiveOptions.RedactAbsolutePaths || !string.IsNullOrWhiteSpace(effectiveOptions.ProjectRootPath))
        {
            string? normalizedProjectRoot = NormalizeRootForPrefixMatch(effectiveOptions.ProjectRootPath);
            current = RedactPathsInText(
                current,
                redactOtherAbsolutePaths: effectiveOptions.RedactAbsolutePaths,
                normalizedProjectRoot: normalizedProjectRoot,
                ref redactionCount);
        }

        if (effectiveOptions.ExtraSensitiveTokens is { Count: > 0 })
        {
            current = RedactExtraTokens(current, effectiveOptions.ExtraSensitiveTokens, ref redactionCount);
        }

        if (effectiveOptions.RedactMachineName
            && !string.IsNullOrWhiteSpace(effectiveOptions.MachineName))
        {
            var machineName = effectiveOptions.MachineName.Trim();
            if (machineName.Length >= DiagnosticSanitizationOptions.MinimumTokenLength)
            {
                current = ReplaceWholeWord(current, machineName, MachinePlaceholder, ref redactionCount);
            }
        }

        if (effectiveOptions.RedactPersonalNames && effectiveOptions.PersonalNames is { Count: > 0 })
        {
            current = RedactPersonalNamesInText(current, effectiveOptions.PersonalNames, ref redactionCount);
        }

        return current;
    }

    public static string SanitizePath(string? path, DiagnosticSanitizationOptions? options = null)
    {
        return SanitizePath(path, options, out _);
    }

    public static string SanitizePath(string? path, DiagnosticSanitizationOptions? options, out int redactionCount)
    {
        redactionCount = 0;
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var effectiveOptions = options ?? DiagnosticSanitizationOptions.CreateDefault();
        if (!effectiveOptions.HasAnyRedactionEnabled)
        {
            return path;
        }

        string trimmed = path.Trim();
        string current = trimmed;

        bool pathAlreadySanitized = false;
        if (effectiveOptions.RedactAbsolutePaths || !string.IsNullOrWhiteSpace(effectiveOptions.ProjectRootPath))
        {
            string? normalizedProjectRoot = NormalizeRootForPrefixMatch(effectiveOptions.ProjectRootPath);
            if (LooksLikeAbsoluteOrFileUriPath(trimmed))
            {
                string? formatted = FormatMatchedPath(
                    trimmed,
                    redactOtherAbsolutePaths: effectiveOptions.RedactAbsolutePaths,
                    normalizedProjectRoot: normalizedProjectRoot);
                if (formatted is not null && !string.Equals(formatted, trimmed, StringComparison.Ordinal))
                {
                    current = formatted;
                    redactionCount++;
                    pathAlreadySanitized = true;
                }
            }
        }

        current = SanitizeText(current, new DiagnosticSanitizationOptions
        {
            RedactAbsolutePaths = !pathAlreadySanitized && effectiveOptions.RedactAbsolutePaths,
            RedactPersonalNames = effectiveOptions.RedactPersonalNames,
            RedactMachineName = effectiveOptions.RedactMachineName,
            RedactSecrets = effectiveOptions.RedactSecrets,
            ProjectRootPath = pathAlreadySanitized ? null : effectiveOptions.ProjectRootPath,
            ExtraSensitiveTokens = effectiveOptions.ExtraSensitiveTokens,
            PersonalNames = effectiveOptions.PersonalNames,
            MachineName = effectiveOptions.MachineName
        }, out int textRedactions);
        redactionCount += textRedactions;

        return current;
    }

    public static string? SanitizeNullablePath(string? path, DiagnosticSanitizationOptions? options, out int redactionCount)
    {
        redactionCount = 0;
        if (path is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return SanitizePath(path, options, out redactionCount);
    }

    private static string RedactSecretsInText(string text, ref int redactionCount)
    {
        int count = 0;

        text = AuthorizationHeaderRegex.Replace(text, m =>
        {
            string val = m.Groups["val"].Value;
            if (IsAlreadyRedactedValue(val))
            {
                return m.Value;
            }

            count++;
            return m.Groups["prefix"].Value + WrapLikeOriginalQuote(val, SecretPlaceholder);
        });

        text = StandaloneBearerRegex.Replace(text, m =>
        {
            string val = m.Groups["val"].Value;
            if (IsAlreadyRedactedValue(val))
            {
                return m.Value;
            }

            count++;
            return m.Groups["prefix"].Value + SecretPlaceholder;
        });

        text = QuotedSecretAssignmentRegex.Replace(text, m =>
        {
            string val = m.Groups["val"].Value;
            if (IsAlreadyRedactedOrEmptyValue(val))
            {
                return m.Value;
            }

            count++;
            string quote = m.Groups["q"].Value;
            return quote + m.Groups["key"].Value + quote + m.Groups["sep"].Value + WrapLikeOriginalQuote(val, SecretPlaceholder);
        });

        text = UnquotedSecretAssignmentRegex.Replace(text, m =>
        {
            string val = m.Groups["val"].Value;
            if (IsAlreadyRedactedOrEmptyValue(val))
            {
                return m.Value;
            }

            count++;
            return m.Groups["key"].Value + m.Groups["sep"].Value + WrapLikeOriginalQuote(val, SecretPlaceholder);
        });

        text = CliSecretFlagRegex.Replace(text, m =>
        {
            string val = m.Groups["val"].Value;
            if (IsAlreadyRedactedOrEmptyValue(val))
            {
                return m.Value;
            }

            count++;
            return m.Groups["prefix"].Value + WrapLikeOriginalQuote(val, SecretPlaceholder);
        });

        redactionCount += count;
        return text;
    }

    private static bool IsAlreadyRedactedValue(string value)
    {
        string unquoted = Unquote(value);
        return string.Equals(unquoted, SecretPlaceholder, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAlreadyRedactedOrEmptyValue(string value)
    {
        string unquoted = Unquote(value);
        return unquoted.Length == 0
            || string.Equals(unquoted, SecretPlaceholder, StringComparison.OrdinalIgnoreCase);
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }

    private static string WrapLikeOriginalQuote(string originalValue, string replacement)
    {
        if (originalValue.Length >= 2 && originalValue[0] == '"' && originalValue[^1] == '"')
        {
            return "\"" + replacement + "\"";
        }

        if (originalValue.Length >= 2 && originalValue[0] == '\'' && originalValue[^1] == '\'')
        {
            return "'" + replacement + "'";
        }

        return replacement;
    }

    private static string RedactPathsInText(
        string text,
        bool redactOtherAbsolutePaths,
        string? normalizedProjectRoot,
        ref int redactionCount)
    {
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (TryMatchPathToken(text, i, out int end))
            {
                string rawPath = text.Substring(i, end - i);
                string? replacement = FormatMatchedPath(rawPath, redactOtherAbsolutePaths, normalizedProjectRoot);
                if (replacement is not null && !string.Equals(replacement, rawPath, StringComparison.Ordinal))
                {
                    sb.Append(replacement);
                    redactionCount++;
                }
                else
                {
                    sb.Append(rawPath);
                }

                i = end;
                continue;
            }

            sb.Append(text[i]);
            i++;
        }

        return sb.ToString();
    }

    private static bool LooksLikeAbsoluteOrFileUriPath(string text)
    {
        return IsFileUriRoot(text, 0, out _)
            || IsExtendedPathRoot(text, 0, out _)
            || IsDriveRoot(text, 0)
            || IsUncRoot(text, 0)
            || IsUnixRoot(text, 0);
    }

    private static bool TryMatchPathToken(string text, int start, out int end)
    {
        end = start;
        int bodyStart;
        bool unixStyle;

        if (IsFileUriRoot(text, start, out int fileUriBodyStart))
        {
            bodyStart = fileUriBodyStart;
            unixStyle = true;
        }
        else if (IsExtendedPathRoot(text, start, out int extendedBodyStart))
        {
            bodyStart = extendedBodyStart;
            unixStyle = false;
        }
        else if (IsDriveRoot(text, start))
        {
            bodyStart = start + 3;
            unixStyle = false;
        }
        else if (IsUncRoot(text, start))
        {
            bodyStart = start + (start + 3 < text.Length && text[start + 2] == '\\' && text[start + 3] == '\\' ? 4 : 2);
            unixStyle = false;
        }
        else if (IsUnixRoot(text, start))
        {
            bodyStart = start + 1;
            unixStyle = true;
        }
        else
        {
            return false;
        }

        var quote = start > 0 && (text[start - 1] == '\'' || text[start - 1] == '"') ? text[start - 1] : '\0';
        var quotedEnd = quote != '\0' ? FindQuotedEnd(text, bodyStart, quote) : -1;
        end = quotedEnd >= 0
            ? quotedEnd
            : TrimTrailingPunctuation(text, start, FindUnquotedEnd(text, bodyStart, unixStyle));
        return end > start;
    }

    private static bool IsFileUriRoot(string text, int i, out int bodyStart)
    {
        bodyStart = i;
        if (i + 7 >= text.Length)
        {
            return false;
        }

        if (i > 0 && !IsPathStartBoundary(text[i - 1]))
        {
            return false;
        }

        if (!text.AsSpan(i).StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int cursor = i + 7;
        if (cursor < text.Length && text[cursor] == '/')
        {
            cursor++;
            // Handle file:///C:/... or file:///C:\...
            if (cursor + 2 < text.Length
                && char.IsAsciiLetter(text[cursor])
                && text[cursor + 1] == ':'
                && (text[cursor + 2] == '/' || text[cursor + 2] == '\\'))
            {
                bodyStart = cursor + 3;
                return true;
            }

            // Handle file:///home/...
            if (cursor < text.Length && !IsUnquotedTerminator(text[cursor]))
            {
                bodyStart = cursor;
                return true;
            }

            return false;
        }

        // Handle file://host/share/...
        if (cursor < text.Length && !IsUnquotedTerminator(text[cursor]))
        {
            bodyStart = cursor;
            return true;
        }

        return false;
    }

    private static bool IsExtendedPathRoot(string text, int i, out int bodyStart)
    {
        bodyStart = i;
        if (i > 0 && !IsPathStartBoundary(text[i - 1]))
        {
            return false;
        }

        // Standard \\?\ or \\.\
        if (i + 4 < text.Length
            && text[i] == '\\'
            && text[i + 1] == '\\'
            && (text[i + 2] == '?' || text[i + 2] == '.')
            && text[i + 3] == '\\')
        {
            int afterPrefix = i + 4;
            if (afterPrefix + 2 < text.Length
                && char.IsAsciiLetter(text[afterPrefix])
                && text[afterPrefix + 1] == ':'
                && (text[afterPrefix + 2] == '\\' || text[afterPrefix + 2] == '/'))
            {
                bodyStart = afterPrefix + 3;
            }
            else
            {
                bodyStart = afterPrefix;
            }

            return true;
        }

        // JSON-escaped \\\\?\\
        if (i + 7 < text.Length
            && text[i] == '\\'
            && text[i + 1] == '\\'
            && text[i + 2] == '\\'
            && text[i + 3] == '\\'
            && (text[i + 4] == '?' || text[i + 4] == '.')
            && text[i + 5] == '\\'
            && text[i + 6] == '\\')
        {
            int afterPrefix = i + 7;
            if (afterPrefix + 3 < text.Length
                && char.IsAsciiLetter(text[afterPrefix])
                && text[afterPrefix + 1] == ':'
                && text[afterPrefix + 2] == '\\')
            {
                bodyStart = afterPrefix + (text[afterPrefix + 3] == '\\' ? 4 : 3);
            }
            else
            {
                bodyStart = afterPrefix;
            }

            return true;
        }

        return false;
    }

    private static bool IsDriveRoot(string text, int i)
    {
        return i + 2 < text.Length
            && char.IsAsciiLetter(text[i])
            && text[i + 1] == ':'
            && (text[i + 2] == '\\' || text[i + 2] == '/')
            && (i == 0 || !char.IsLetterOrDigit(text[i - 1]));
    }

    private static bool IsUncRoot(string text, int i)
    {
        if (i > 0 && !IsPathStartBoundary(text[i - 1]))
        {
            return false;
        }

        // Standard \\host\share
        if (i + 2 < text.Length
            && text[i] == '\\'
            && text[i + 1] == '\\'
            && text[i + 2] != '\\'
            && !IsUnquotedTerminator(text[i + 2]))
        {
            return true;
        }

        // JSON-escaped \\\\host\\share
        if (i + 4 < text.Length
            && text[i] == '\\'
            && text[i + 1] == '\\'
            && text[i + 2] == '\\'
            && text[i + 3] == '\\'
            && text[i + 4] != '\\'
            && !IsUnquotedTerminator(text[i + 4]))
        {
            return true;
        }

        return false;
    }

    private static bool IsUnixRoot(string text, int i)
    {
        if (i + 1 >= text.Length
            || text[i] != '/'
            || text[i + 1] == '/'
            || IsUnquotedTerminator(text[i + 1])
            || (i > 0 && !IsPathStartBoundary(text[i - 1])))
        {
            return false;
        }

        if (i > 0 && text[i - 1] == '>')
        {
            ReadOnlySpan<char> prefix = text.AsSpan(0, i);
            if (prefix.EndsWith(ProjectRootPlaceholder, StringComparison.Ordinal)
                || prefix.EndsWith(PathPlaceholder, StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (var j = i + 2; j < text.Length - 1 && !IsUnquotedTerminator(text[j]); j++)
        {
            if (text[j] == '/' && !IsUnquotedTerminator(text[j + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPathStartBoundary(char c)
    {
        return char.IsWhiteSpace(c) || c is '\'' or '"' or '(' or '[' or '{' or '=' or ',' or ';' or '<' or '>' or ':';
    }

    private static bool IsUnquotedTerminator(char c)
    {
        return char.IsWhiteSpace(c) || c is '"' or '\'' or '<' or '>' or '|' or '*' or '?' or ':';
    }

    private static int FindQuotedEnd(string text, int from, char quote)
    {
        for (var j = from; j < text.Length; j++)
        {
            var c = text[j];
            if (c == quote)
            {
                return j;
            }

            if (c == '\n' || c == '\r')
            {
                return -1;
            }
        }

        return -1;
    }

    private static int FindUnquotedEnd(string text, int from, bool unixStyle)
    {
        var j = from;
        while (j < text.Length)
        {
            var c = text[j];
            if (c == ' ' && ContinuesAfterSpace(text, j + 1, unixStyle))
            {
                j++;
                continue;
            }

            if (IsUnquotedTerminator(c))
            {
                break;
            }

            j++;
        }

        return j;
    }

    private static bool ContinuesAfterSpace(string text, int k, bool unixStyle)
    {
        var atTokenStart = true;
        for (var j = k; j < text.Length; j++)
        {
            var c = text[j];
            if (c == ' ')
            {
                atTokenStart = true;
                continue;
            }

            if (IsUnquotedTerminator(c))
            {
                return false;
            }

            if (atTokenStart
                && (c == '/'
                    || IsDriveRoot(text, j)
                    || IsUncRoot(text, j)
                    || IsExtendedPathRoot(text, j, out _)
                    || IsFileUriRoot(text, j, out _)))
            {
                return false;
            }

            atTokenStart = false;
            if (c == '/' || (!unixStyle && c == '\\'))
            {
                return true;
            }
        }

        return false;
    }

    private static int TrimTrailingPunctuation(string text, int start, int end)
    {
        while (end > start)
        {
            var c = text[end - 1];
            if (c is '.' or ',' or ';')
            {
                end--;
                continue;
            }

            if ((c == ')' && ClosersExceedOpeners(text, start, end, '(', ')'))
                || (c == ']' && ClosersExceedOpeners(text, start, end, '[', ']'))
                || (c == '}' && ClosersExceedOpeners(text, start, end, '{', '}')))
            {
                end--;
                continue;
            }

            break;
        }

        return end;
    }

    private static bool ClosersExceedOpeners(string text, int start, int end, char opener, char closer)
    {
        var balance = 0;
        for (var j = start; j < end; j++)
        {
            if (text[j] == opener)
            {
                balance++;
            }
            else if (text[j] == closer)
            {
                balance--;
            }
        }

        return balance < 0;
    }

    private static string? FormatMatchedPath(
        string rawPath,
        bool redactOtherAbsolutePaths,
        string? normalizedProjectRoot)
    {
        string normalizedCandidate = NormalizePathForMatching(rawPath);

        if (!string.IsNullOrEmpty(normalizedProjectRoot))
        {
            if (string.Equals(normalizedCandidate, normalizedProjectRoot, StringComparison.OrdinalIgnoreCase))
            {
                return ProjectRootPlaceholder;
            }

            if (normalizedCandidate.StartsWith(normalizedProjectRoot + "/", StringComparison.OrdinalIgnoreCase))
            {
                string relative = normalizedCandidate[(normalizedProjectRoot.Length + 1)..].TrimStart('/');
                return relative.Length == 0
                    ? ProjectRootPlaceholder
                    : ProjectRootPlaceholder + "/" + relative;
            }
        }

        if (!redactOtherAbsolutePaths)
        {
            return null;
        }

        string basename = ExtractSafeBasename(normalizedCandidate);
        if (string.IsNullOrEmpty(basename))
        {
            return PathPlaceholder;
        }

        return PathPlaceholder + "/" + basename;
    }

    private static string? NormalizeRootForPrefixMatch(string? projectRootPath)
    {
        if (string.IsNullOrWhiteSpace(projectRootPath))
        {
            return null;
        }

        string normalized = NormalizePathForMatching(projectRootPath.Trim());
        return normalized.Length == 0 ? null : normalized;
    }

    private static string NormalizePathForMatching(string path)
    {
        string s = path.Trim();

        // Unescape JSON-doubled backslashes when present in Windows/UNC/extended paths.
        if (s.Contains("\\\\", StringComparison.Ordinal))
        {
            bool looksEscaped = s.StartsWith("\\\\\\\\", StringComparison.Ordinal)
                || (s.Length >= 4 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] == '\\' && s[3] == '\\');
            if (looksEscaped)
            {
                s = s.Replace("\\\\", "\\", StringComparison.Ordinal);
            }
        }

        if (s.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            string rest = s[8..];
            if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':')
            {
                s = rest;
            }
            else
            {
                s = "/" + rest;
            }

            if (s.Contains('%', StringComparison.Ordinal))
            {
                try
                {
                    s = Uri.UnescapeDataString(s);
                }
                catch (UriFormatException)
                {
                }
            }
        }
        else if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            s = "//" + s[7..];
            if (s.Contains('%', StringComparison.Ordinal))
            {
                try
                {
                    s = Uri.UnescapeDataString(s);
                }
                catch (UriFormatException)
                {
                }
            }
        }

        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            s = "//" + s[8..];
        }
        else if (s.StartsWith(@"\\?\", StringComparison.Ordinal)
            || s.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            s = s[4..];
        }

        s = s.Replace('\\', '/');

        // Collapse duplicate slashes while keeping leading "//" for UNC paths.
        bool isUnc = s.StartsWith("//", StringComparison.Ordinal);
        string body = isUnc ? s[2..] : s;
        while (body.Contains("//", StringComparison.Ordinal))
        {
            body = body.Replace("//", "/", StringComparison.Ordinal);
        }

        s = isUnc ? "//" + body : body;
        return s.TrimEnd('/');
    }

    private static string ExtractSafeBasename(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return string.Empty;
        }

        // Bare drive root like "C:" has no filename segment.
        if (normalizedPath.Length == 2 && char.IsAsciiLetter(normalizedPath[0]) && normalizedPath[1] == ':')
        {
            return string.Empty;
        }

        // Bare UNC host/share like "//server" or "//server/share" should not expose host or share name.
        if (normalizedPath.StartsWith("//", StringComparison.Ordinal))
        {
            string[] uncParts = normalizedPath[2..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            return uncParts.Length <= 2 ? string.Empty : uncParts[^1];
        }

        int lastSlash = normalizedPath.LastIndexOf('/');
        if (lastSlash < 0)
        {
            return string.Empty;
        }

        string candidate = normalizedPath[(lastSlash + 1)..];
        if (candidate.Length == 0 || candidate == "." || candidate == "..")
        {
            return string.Empty;
        }

        return candidate;
    }

    private static string RedactExtraTokens(string text, IReadOnlyList<string> extraTokens, ref int redactionCount)
    {
        var ordered = extraTokens
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(static t => t.Trim())
            .Where(static t => t.Length >= DiagnosticSanitizationOptions.MinimumTokenLength
                || t.Contains('\\', StringComparison.Ordinal)
                || t.Contains('/', StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static t => t.Length)
            .ToArray();

        string result = text;
        for (int i = 0; i < ordered.Length; i++)
        {
            string token = ordered[i];
            if (token.Contains('\\', StringComparison.Ordinal) || token.Contains('/', StringComparison.Ordinal))
            {
                result = ReplaceSubstringIgnoreCase(result, token, SecretPlaceholder, ref redactionCount);
            }
            else if (token.All(IsWordChar))
            {
                result = ReplaceWholeWord(result, token, SecretPlaceholder, ref redactionCount);
            }
            else
            {
                result = ReplaceSubstringIgnoreCase(result, token, SecretPlaceholder, ref redactionCount);
            }
        }

        return result;
    }

    private static string RedactPersonalNamesInText(string text, IReadOnlyList<string> personalNames, ref int redactionCount)
    {
        var ordered = personalNames
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n.Trim())
            .Where(static n => n.Length >= DiagnosticSanitizationOptions.MinimumTokenLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static n => n.Length)
            .ToArray();

        string result = text;
        for (int i = 0; i < ordered.Length; i++)
        {
            result = ReplaceWholeWord(result, ordered[i], UserPlaceholder, ref redactionCount);
        }

        return result;
    }

    private static string ReplaceWholeWord(string text, string word, string placeholder, ref int redactionCount)
    {
        var sb = new StringBuilder(text.Length);
        var position = 0;
        while (position < text.Length)
        {
            var index = text.IndexOf(word, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                break;
            }

            var after = index + word.Length;
            var startsWord = index == 0 || !IsWordChar(text[index - 1]);
            var endsWord = after >= text.Length || !IsWordChar(text[after]);
            var insidePlaceholder = index > 0 && text[index - 1] == '<' && after < text.Length && text[after] == '>';
            sb.Append(text, position, index - position);
            if (startsWord && endsWord && !insidePlaceholder)
            {
                sb.Append(placeholder);
                redactionCount++;
            }
            else
            {
                sb.Append(text, index, word.Length);
            }

            position = after;
        }

        sb.Append(text, position, text.Length - position);
        return sb.ToString();
    }

    private static string ReplaceSubstringIgnoreCase(string text, string token, string placeholder, ref int redactionCount)
    {
        var sb = new StringBuilder(text.Length);
        var position = 0;
        while (position < text.Length)
        {
            var index = text.IndexOf(token, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                break;
            }

            var after = index + token.Length;
            var insidePlaceholder = index > 0 && text[index - 1] == '<' && after < text.Length && text[after] == '>';
            sb.Append(text, position, index - position);
            if (!insidePlaceholder)
            {
                sb.Append(placeholder);
                redactionCount++;
            }
            else
            {
                sb.Append(text, index, token.Length);
            }

            position = after;
        }

        sb.Append(text, position, text.Length - position);
        return sb.ToString();
    }

    private static void AddPersonalName(List<string> names, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var trimmed = name.Trim();
        if (trimmed.Length < DiagnosticSanitizationOptions.MinimumTokenLength)
        {
            return;
        }

        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        names.Add(trimmed);
    }

    private static bool IsWordChar(char c)
    {
        return char.IsLetterOrDigit(c) || c == '_';
    }
}
