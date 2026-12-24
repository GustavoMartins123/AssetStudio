#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Diagnostics;
using AssetStudio.Performance;

namespace AssetStudio.UseCases;

/// <summary>
/// Input snapshot used to assemble a <see cref="SanitizedDiagnosticReport"/>.
/// </summary>
public sealed class DiagnosticReportInput
{
    public string? AppVersion { get; init; }
    public string? OperatingSystem { get; init; }
    public string? Architecture { get; init; }
    public string? Runtime { get; init; }
    public DateTimeOffset? GeneratedUtc { get; init; }
    public string? SourceLogFile { get; init; }
    public int OmittedErrorCount { get; init; }
    public IReadOnlyDictionary<string, string>? ActiveSettings { get; init; }
    public IReadOnlyList<SanitizedDiagnosticErrorEntry>? ErrorEntries { get; init; }
    public IReadOnlyList<AssetDiagnostic>? OperationDiagnostics { get; init; }
    public IReadOnlyList<SanitizedUnreadableFileEntry>? UnreadableFiles { get; init; }
    public IReadOnlyList<SanitizedPluginSummaryEntry>? PluginSummaries { get; init; }
    public PerformanceRegressionReport? PerformanceMetrics { get; init; }
}

/// <summary>
/// Result returned after atomically exporting a diagnostic report to disk.
/// </summary>
public sealed record DiagnosticReportExportResult(
    string OutputPath,
    long ByteSize,
    bool IsSanitized,
    int EntryCount,
    int RedactionCount);

/// <summary>
/// Shared headless facade for constructing, sanitizing, and atomically exporting diagnostic reports
/// across GUI and CLI workflows.
/// </summary>
public static class DiagnosticReportUseCases
{
    public const int DefaultMaxHeadEntries = 100;
    public const int DefaultMaxTailEntries = 100;
    public const int DefaultMaxEntryDetailsCharacters = 16_384;
    public const long DefaultMaxSinglePassLogBytes = 32L * 1024 * 1024;
    private const long LargeLogEdgeWindowBytes = 8L * 1024 * 1024;
    public const string DefaultCrashLogHeader = "AssetStudio Avalonia crash report";
    private const string CrashLogTimestampPrefix = "Created at:";

    public static SanitizedDiagnosticReport BuildReport(
        DiagnosticReportInput input,
        DiagnosticSanitizationOptions? sanitization = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        var effectiveSanitization = sanitization ?? DiagnosticSanitizationOptions.CreateDefault();
        bool applySanitization = effectiveSanitization.HasAnyRedactionEnabled;
        int totalRedactions = 0;

        string SanitizeField(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (!applySanitization)
            {
                return value;
            }

            string sanitized = DiagnosticReportSanitizer.SanitizeText(value, effectiveSanitization, out int count);
            totalRedactions += count;
            return sanitized;
        }

        string? SanitizeNullableField(string? value)
        {
            if (value is null)
            {
                return null;
            }

            return SanitizeField(value);
        }

        string SanitizePathField(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            if (!applySanitization)
            {
                return path;
            }

            string sanitized = DiagnosticReportSanitizer.SanitizePath(path, effectiveSanitization, out int count);
            totalRedactions += count;
            return sanitized;
        }

        string? SanitizeNullablePathField(string? path)
        {
            if (path is null)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            return SanitizePathField(path);
        }

        string appVersion = SanitizeField(string.IsNullOrWhiteSpace(input.AppVersion)
            ? ExportBuildIdentity.Resolve(typeof(DiagnosticReportUseCases).Assembly).DisplayVersion
            : input.AppVersion);
        string os = SanitizeField(string.IsNullOrWhiteSpace(input.OperatingSystem)
            ? RuntimeInformation.OSDescription
            : input.OperatingSystem);
        string arch = SanitizeField(string.IsNullOrWhiteSpace(input.Architecture)
            ? RuntimeInformation.OSArchitecture.ToString()
            : input.Architecture);
        string runtime = SanitizeField(string.IsNullOrWhiteSpace(input.Runtime)
            ? RuntimeInformation.FrameworkDescription
            : input.Runtime);
        string? sourceLog = SanitizeNullablePathField(input.SourceLogFile);

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.ActiveSettings is { Count: > 0 })
        {
            foreach (var kvp in input.ActiveSettings.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(kvp.Key))
                {
                    continue;
                }

                string key = kvp.Key.Trim();
                string rawVal = kvp.Value ?? string.Empty;
                if (applySanitization && effectiveSanitization.RedactSecrets && DiagnosticReportSanitizer.IsSensitiveKeyName(key))
                {
                    if (!string.IsNullOrEmpty(rawVal)
                        && !string.Equals(rawVal, DiagnosticReportSanitizer.SecretPlaceholder, StringComparison.OrdinalIgnoreCase))
                    {
                        totalRedactions++;
                    }

                    settings[key] = DiagnosticReportSanitizer.SecretPlaceholder;
                    continue;
                }

                bool looksLikePathKey = key.EndsWith("Path", StringComparison.OrdinalIgnoreCase)
                    || key.EndsWith("Root", StringComparison.OrdinalIgnoreCase)
                    || key.EndsWith("Folder", StringComparison.OrdinalIgnoreCase)
                    || key.EndsWith("Directory", StringComparison.OrdinalIgnoreCase)
                    || key.EndsWith("File", StringComparison.OrdinalIgnoreCase);

                settings[key] = looksLikePathKey
                    ? SanitizePathField(rawVal)
                    : SanitizeField(rawVal);
            }
        }

        var sanitizedErrors = new List<SanitizedDiagnosticErrorEntry>(input.ErrorEntries?.Count ?? 0);
        if (input.ErrorEntries is { Count: > 0 })
        {
            for (int i = 0; i < input.ErrorEntries.Count; i++)
            {
                var entry = input.ErrorEntries[i];
                if (entry is null)
                {
                    continue;
                }

                sanitizedErrors.Add(new SanitizedDiagnosticErrorEntry(
                    TimestampUtc: entry.TimestampUtc?.ToUniversalTime(),
                    Source: SanitizeField(entry.Source),
                    Severity: string.IsNullOrWhiteSpace(entry.Severity) ? "Error" : SanitizeField(entry.Severity),
                    Message: SanitizeField(entry.Message),
                    Details: SanitizeNullableField(entry.Details)));
            }
        }

        var sanitizedOpDiags = new List<SanitizedOperationDiagnosticEntry>(input.OperationDiagnostics?.Count ?? 0);
        if (input.OperationDiagnostics is { Count: > 0 })
        {
            for (int i = 0; i < input.OperationDiagnostics.Count; i++)
            {
                var diag = input.OperationDiagnostics[i];
                if (diag is null)
                {
                    continue;
                }

                sanitizedOpDiags.Add(new SanitizedOperationDiagnosticEntry(
                    Code: diag.Code ?? string.Empty,
                    Stage: diag.Stage.ToString(),
                    Severity: diag.Severity.ToString(),
                    Message: SanitizeField(diag.Message),
                    FilePath: SanitizeNullablePathField(diag.FilePath),
                    ObjectPathId: diag.ObjectPathId,
                    AssetType: diag.AssetType?.ToString(),
                    EngineVersion: SanitizeNullableField(diag.EngineVersion),
                    ByteOffset: diag.ByteOffset));
            }
        }

        var sanitizedUnreadable = new List<SanitizedUnreadableFileEntry>(input.UnreadableFiles?.Count ?? 0);
        if (input.UnreadableFiles is { Count: > 0 })
        {
            for (int i = 0; i < input.UnreadableFiles.Count; i++)
            {
                var item = input.UnreadableFiles[i];
                if (item is null)
                {
                    continue;
                }

                sanitizedUnreadable.Add(new SanitizedUnreadableFileEntry(
                    FilePath: SanitizePathField(item.FilePath),
                    Reason: SanitizeField(item.Reason),
                    Code: item.Code,
                    Details: SanitizeNullableField(item.Details)));
            }
        }

        var sanitizedPlugins = new List<SanitizedPluginSummaryEntry>(input.PluginSummaries?.Count ?? 0);
        if (input.PluginSummaries is { Count: > 0 })
        {
            for (int i = 0; i < input.PluginSummaries.Count; i++)
            {
                var plugin = input.PluginSummaries[i];
                if (plugin is null)
                {
                    continue;
                }

                sanitizedPlugins.Add(new SanitizedPluginSummaryEntry(
                    PluginId: SanitizeField(plugin.PluginId),
                    Name: SanitizeField(plugin.Name),
                    Version: SanitizeField(plugin.Version),
                    Origin: SanitizeField(plugin.Origin),
                    Status: SanitizeField(plugin.Status),
                    IsEnabled: plugin.IsEnabled,
                    LastFaultCode: plugin.LastFaultCode,
                    LastFaultMessage: SanitizeNullableField(plugin.LastFaultMessage)));
            }
        }

        int omittedErrorCount = Math.Max(0, input.OmittedErrorCount);
        var summaryCounts = new DiagnosticReportSummaryCounts(
            ErrorCount: sanitizedErrors.Count,
            OmittedErrorCount: omittedErrorCount,
            OperationDiagnosticCount: sanitizedOpDiags.Count,
            UnreadableFileCount: sanitizedUnreadable.Count,
            PluginCount: sanitizedPlugins.Count,
            ActiveSettingCount: settings.Count,
            RedactionCount: totalRedactions);

        return new SanitizedDiagnosticReport
        {
            SchemaVersion = SanitizedDiagnosticReport.CurrentSchemaVersion,
            GeneratedUtc = (input.GeneratedUtc ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            IsSanitized = effectiveSanitization.IsFullySanitized,
            AppVersion = appVersion,
            OperatingSystem = os,
            Architecture = arch,
            Runtime = runtime,
            SourceLogFile = sourceLog,
            ActiveSettings = settings,
            ErrorEntries = sanitizedErrors,
            OperationDiagnostics = sanitizedOpDiags,
            UnreadableFiles = sanitizedUnreadable,
            PluginSummaries = sanitizedPlugins,
            SummaryCounts = summaryCounts,
            PerformanceMetrics = input.PerformanceMetrics
        };
    }

    public static string FormatPlainText(SanitizedDiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        string text = report.ToText();
        if (report.PerformanceMetrics is null)
        {
            return text;
        }

        return text + Environment.NewLine + PerformanceReportExporter.FormatPlainTextSummary(report.PerformanceMetrics);
    }

    public static SanitizedDiagnosticReport BuildReportFromLogFile(
        string logFilePath,
        string? appVersion = null,
        DiagnosticSanitizationOptions? sanitization = null)
    {
        return BuildReportFromLogFile(
            logFilePath,
            appVersion,
            sanitization,
            DefaultMaxHeadEntries,
            DefaultMaxTailEntries);
    }

    public static SanitizedDiagnosticReport BuildReportFromLogFile(
        string logFilePath,
        string? appVersion,
        DiagnosticSanitizationOptions? sanitization,
        int maxHeadEntries,
        int maxTailEntries)
    {
        return BuildReportFromLogFile(
            logFilePath,
            appVersion,
            sanitization,
            maxHeadEntries,
            maxTailEntries,
            DefaultCrashLogHeader);
    }

    public static SanitizedDiagnosticReport BuildReportFromLogFile(
        string logFilePath,
        string? appVersion,
        DiagnosticSanitizationOptions? sanitization,
        int maxHeadEntries,
        int maxTailEntries,
        string? crashLogHeader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logFilePath);
        if (maxHeadEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHeadEntries), "Maximum head entries must be positive.");
        }

        if (maxTailEntries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTailEntries), "Maximum tail entries cannot be negative.");
        }

        string effectiveCrashLogHeader = string.IsNullOrWhiteSpace(crashLogHeader)
            ? DefaultCrashLogHeader
            : crashLogHeader.Trim();

        string fullLogPath = Path.GetFullPath(logFilePath);
        if (!File.Exists(fullLogPath))
        {
            throw new FileNotFoundException($"Diagnostic log file was not found: '{Path.GetFileName(fullLogPath)}'.", fullLogPath);
        }

        var (entries, omittedCount) = ReadBoundedLogEntries(fullLogPath, maxHeadEntries, maxTailEntries, effectiveCrashLogHeader);

        var input = new DiagnosticReportInput
        {
            AppVersion = appVersion,
            SourceLogFile = fullLogPath,
            ErrorEntries = entries,
            OmittedErrorCount = omittedCount
        };

        return BuildReport(input, sanitization);
    }

    public static DiagnosticReportExportResult ExportReportToFile(
        SanitizedDiagnosticReport report,
        string outputFilePath,
        bool asJson = true)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);

        string fullOutputPath = Path.GetFullPath(outputFilePath);
        string? directory = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string rendered = asJson ? report.ToJson(indented: true) : FormatPlainText(report);
        byte[] payload = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(rendered);

        string tempPath = fullOutputPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }

        int entryCount = report.ErrorEntries.Count
            + report.OperationDiagnostics.Count
            + report.UnreadableFiles.Count
            + report.PluginSummaries.Count;

        return new DiagnosticReportExportResult(
            OutputPath: fullOutputPath,
            ByteSize: payload.LongLength,
            IsSanitized: report.IsSanitized,
            EntryCount: entryCount,
            RedactionCount: report.SummaryCounts.RedactionCount);
    }

    private static (List<SanitizedDiagnosticErrorEntry> Entries, int OmittedCount) ReadBoundedLogEntries(
        string fullLogPath,
        int maxHeadEntries,
        int maxTailEntries,
        string crashLogHeader)
    {
        var head = new List<SanitizedDiagnosticErrorEntry>(Math.Min(maxHeadEntries, 128));
        var tail = maxTailEntries > 0 ? new Queue<SanitizedDiagnosticErrorEntry>(Math.Min(maxTailEntries, 128)) : null;
        int omittedCount = 0;

        void Collect(SanitizedDiagnosticErrorEntry entry)
        {
            if (head.Count < maxHeadEntries)
            {
                head.Add(entry);
                return;
            }

            if (tail is null)
            {
                omittedCount++;
                return;
            }

            if (tail.Count == maxTailEntries)
            {
                tail.Dequeue();
                omittedCount++;
            }

            tail.Enqueue(entry);
        }

        var fileInfo = new FileInfo(fullLogPath);
        if (fileInfo.Length <= DefaultMaxSinglePassLogBytes)
        {
            using var stream = new FileStream(fullLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            ParseStreamIntoCollector(reader, Collect, maxBytesToRead: long.MaxValue, crashLogHeader);
        }
        else
        {
            // For multi-gigabyte logs, bound memory and CPU by sampling the head window and tail window only.
            using var stream = new FileStream(fullLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using (var headReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16_384, leaveOpen: true))
            {
                ParseStreamIntoCollector(headReader, Collect, maxBytesToRead: LargeLogEdgeWindowBytes, crashLogHeader);
            }

            long tailStart = Math.Max(0, stream.Length - LargeLogEdgeWindowBytes);
            if (tailStart > LargeLogEdgeWindowBytes)
            {
                omittedCount = Math.Max(1, omittedCount + 1);
                stream.Seek(tailStart, SeekOrigin.Begin);
                using var tailReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: true);
                // Discard partial first line after seek.
                tailReader.ReadLine();
                ParseStreamIntoCollector(tailReader, Collect, maxBytesToRead: LargeLogEdgeWindowBytes + 65_536, crashLogHeader);
            }
        }

        if (tail is { Count: > 0 })
        {
            head.AddRange(tail);
        }

        return (head, omittedCount);
    }

    private static void ParseStreamIntoCollector(
        StreamReader reader,
        Action<SanitizedDiagnosticErrorEntry> collect,
        long maxBytesToRead,
        string crashLogHeader)
    {
        var currentLines = new List<string>();
        int currentCharBudget = 0;
        bool currentTruncated = false;
        bool inCrashBlock = false;
        long approxCharsRead = 0;

        void FlushCurrent()
        {
            if (currentLines.Count == 0)
            {
                return;
            }

            var entry = BuildParsedEntry(currentLines, inCrashBlock, currentTruncated);
            if (entry is not null)
            {
                collect(entry);
            }

            currentLines.Clear();
            currentCharBudget = 0;
            currentTruncated = false;
            inCrashBlock = false;
        }

        void AppendBoundedLine(string line)
        {
            if (currentTruncated)
            {
                return;
            }

            int remaining = DefaultMaxEntryDetailsCharacters - currentCharBudget;
            if (remaining <= 0)
            {
                currentTruncated = true;
                return;
            }

            if (line.Length > remaining)
            {
                currentLines.Add(line[..remaining] + " ... [truncated]");
                currentCharBudget = DefaultMaxEntryDetailsCharacters;
                currentTruncated = true;
                return;
            }

            currentLines.Add(line);
            currentCharBudget += line.Length + 1;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            approxCharsRead += line.Length + 2;
            if (approxCharsRead > maxBytesToRead)
            {
                break;
            }

            if (string.Equals(line.Trim(), crashLogHeader, StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrent();
                inCrashBlock = true;
                AppendBoundedLine(line);
                continue;
            }

            if (inCrashBlock)
            {
                if (IsSeparatorLine(line))
                {
                    FlushCurrent();
                    continue;
                }

                AppendBoundedLine(line);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                FlushCurrent();
                continue;
            }

            if (IsSeparatorLine(line))
            {
                FlushCurrent();
                continue;
            }

            bool isContinuation = currentLines.Count > 0 && IsContinuationLine(line);
            if (isContinuation)
            {
                AppendBoundedLine(line);
            }
            else
            {
                FlushCurrent();
                AppendBoundedLine(line);
            }
        }

        FlushCurrent();
    }

    private static SanitizedDiagnosticErrorEntry? BuildParsedEntry(
        List<string> lines,
        bool isCrashBlock,
        bool wasTruncated)
    {
        if (lines.Count == 0)
        {
            return null;
        }

        if (isCrashBlock)
        {
            DateTimeOffset? timestamp = null;
            string source = "CrashLog";
            int detailStartIndex = 1;

            if (lines.Count > 1 && lines[1].StartsWith(CrashLogTimestampPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string rawTs = lines[1][CrashLogTimestampPrefix.Length..].Trim();
                timestamp = TryParseTimestamp(rawTs);
                detailStartIndex = 2;
            }

            if (detailStartIndex < lines.Count && !string.IsNullOrWhiteSpace(lines[detailStartIndex]))
            {
                source = lines[detailStartIndex].Trim();
                detailStartIndex++;
            }

            string details = detailStartIndex < lines.Count
                ? string.Join(Environment.NewLine, lines.Skip(detailStartIndex)).TrimEnd()
                : source;
            if (wasTruncated && !details.EndsWith("[truncated]", StringComparison.Ordinal))
            {
                details += Environment.NewLine + "... [truncated]";
            }

            string message = ExtractFirstNonEmptyLine(details) ?? source;
            return new SanitizedDiagnosticErrorEntry(timestamp, source, "Error", message, details);
        }

        string firstLine = lines[0].Trim();
        DateTimeOffset? parsedTimestamp = TryExtractLeadingTimestamp(firstLine, out string remainder);
        string severity = InferSeverity(remainder);
        string detailsText = string.Join(Environment.NewLine, lines).TrimEnd();
        if (wasTruncated && !detailsText.EndsWith("[truncated]", StringComparison.Ordinal))
        {
            detailsText += Environment.NewLine + "... [truncated]";
        }

        string messageText = string.IsNullOrWhiteSpace(remainder) ? firstLine : remainder;
        return new SanitizedDiagnosticErrorEntry(
            parsedTimestamp,
            Source: "LogFile",
            Severity: severity,
            Message: messageText,
            Details: lines.Count > 1 || wasTruncated ? detailsText : null);
    }

    private static bool IsSeparatorLine(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length < 8)
        {
            return false;
        }

        char first = trimmed[0];
        if (first is not ('=' or '-'))
        {
            return false;
        }

        for (int i = 1; i < trimmed.Length; i++)
        {
            if (trimmed[i] != first)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsContinuationLine(string line)
    {
        return line.StartsWith("   at ", StringComparison.Ordinal)
            || line.StartsWith("\tat ", StringComparison.Ordinal)
            || line.StartsWith("  at ", StringComparison.Ordinal)
            || line.StartsWith(" --->", StringComparison.Ordinal)
            || line.StartsWith("--->", StringComparison.Ordinal)
            || line.StartsWith("   --- End of ", StringComparison.Ordinal)
            || line.StartsWith("--- End of ", StringComparison.Ordinal);
    }

    private static DateTimeOffset? TryExtractLeadingTimestamp(string line, out string remainder)
    {
        remainder = line;
        if (line.Length < 19)
        {
            return null;
        }

        // Handle "yyyy-MM-dd HH:mm:ss ..." or ISO-8601 prefix
        if (char.IsDigit(line[0]) && line[4] == '-' && line[7] == '-' && (line[10] == ' ' || line[10] == 'T'))
        {
            int endIdx = line.IndexOf(' ', 11);
            string candidate = endIdx > 0 ? line[..endIdx] : line[..19];
            DateTimeOffset? parsed = TryParseTimestamp(candidate);
            if (parsed.HasValue)
            {
                remainder = endIdx > 0 ? line[(endIdx + 1)..].TrimStart(' ', '-', ':') : string.Empty;
                return parsed;
            }

            if (line.Length >= 19)
            {
                parsed = TryParseTimestamp(line[..19]);
                if (parsed.HasValue)
                {
                    remainder = line[19..].TrimStart(' ', '-', ':');
                    return parsed;
                }
            }
        }

        return null;
    }

    private static DateTimeOffset? TryParseTimestamp(string raw)
    {
        if (DateTimeOffset.TryParseExact(
            raw,
            new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.fffZ", "O" },
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dto))
        {
            return dto;
        }

        return null;
    }

    private static string InferSeverity(string text)
    {
        if (text.Contains("[WARN", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("WARN:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase))
        {
            return "Warning";
        }

        if (text.Contains("[INFO", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("INFO:", StringComparison.OrdinalIgnoreCase))
        {
            return "Info";
        }

        return "Error";
    }

    private static string? ExtractFirstNonEmptyLine(string text)
    {
        using var sr = new StringReader(text);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return null;
    }
}
