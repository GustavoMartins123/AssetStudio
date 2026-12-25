#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Tests.Endurance;

public sealed record EnduranceCheckpointState(
    int SchemaVersion,
    int Seed,
    string ProfileName,
    double AccumulatedElapsedSeconds,
    long TotalCompletedIterations,
    Dictionary<string, long> ScenarioIterations,
    List<EnduranceResourceSample> Samples,
    DateTimeOffset SavedUtc);

public sealed record EnduranceRunReport(
    int SchemaVersion,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    string ProfileName,
    int Seed,
    long TotalIterations,
    Dictionary<string, long> ScenarioIterations,
    EnduranceStabilityVerdict Verdict,
    IReadOnlyList<EnduranceResourceSample> Samples);

internal static class EnduranceJsonSerialization
{
    internal static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    internal static void WriteAtomically<T>(string path, T payload)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, CreateOptions());
        WriteBytesAtomically(path, utf8);
    }

    internal static void WriteBytesAtomically(string path, byte[] utf8)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Destination path must not be empty.", nameof(path));
        }

        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{fullPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(utf8, 0, utf8.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }
}

public static class EnduranceCheckpointStore
{
    public const int CurrentSchemaVersion = 1;

    public static void Save(string path, EnduranceCheckpointState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        EnduranceJsonSerialization.WriteAtomically(path, state);
    }

    public static bool TryLoad(string path, out EnduranceCheckpointState? state)
    {
        state = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            EnduranceCheckpointState? loaded = JsonSerializer.Deserialize<EnduranceCheckpointState>(
                stream,
                EnduranceJsonSerialization.CreateOptions());
            if (loaded == null
                || loaded.SchemaVersion <= 0
                || loaded.ScenarioIterations == null
                || loaded.Samples == null)
            {
                return false;
            }

            state = loaded;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return false;
        }
    }
}

public static class EnduranceReportWriter
{
    public const int CurrentSchemaVersion = 1;

    public static void WriteJson(string path, EnduranceRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        EnduranceJsonSerialization.WriteAtomically(path, report);
    }

    public static void WriteSummary(string path, EnduranceRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        byte[] utf8 = Encoding.UTF8.GetBytes(FormatSummary(report));
        EnduranceJsonSerialization.WriteBytesAtomically(path, utf8);
    }

    public static string FormatSummary(EnduranceRunReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        TimeSpan duration = report.FinishedUtc - report.StartedUtc;
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# AssetStudio Endurance Report");
        sb.AppendLine();
        sb.AppendLine($"- Verdict: **{(report.Verdict.Passed ? "PASS" : "FAIL")}**");
        sb.AppendLine($"- Classification: `{report.Verdict.OverallClassification}`");
        sb.AppendLine($"- Profile: `{report.ProfileName}`");
        sb.AppendLine($"- Seed: `{report.Seed}`");
        sb.AppendLine($"- Duration: `{duration:c}`");
        sb.AppendLine($"- Total iterations: `{report.TotalIterations:N0}`");
        sb.AppendLine($"- Samples captured: `{report.Samples.Count:N0}`");

        if (report.ScenarioIterations.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Scenarios");
            sb.AppendLine();
            sb.AppendLine("| Scenario | Iterations |");
            sb.AppendLine("| --- | ---: |");
            foreach (KeyValuePair<string, long> pair in report.ScenarioIterations)
            {
                sb.AppendLine($"| {pair.Key} | {pair.Value:N0} |");
            }
        }

        if (report.Verdict.SurvivingWeakReferences.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Surviving WeakReferences");
            sb.AppendLine();
            foreach (string label in report.Verdict.SurvivingWeakReferences)
            {
                sb.AppendLine($"- `{label}`");
            }
        }

        if (report.Verdict.FailureReasons.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Failure Reasons");
            sb.AppendLine();
            foreach (string reason in report.Verdict.FailureReasons)
            {
                sb.AppendLine($"- {reason}");
            }
        }

        if (report.Verdict.Trends.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Resource Trends");
            sb.AppendLine();
            sb.AppendLine("| Metric | Baseline | Peak | Post-Cleanup | Slope/Step | Classification | Detail |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | --- | --- |");
            foreach (EnduranceMetricTrend trend in report.Verdict.Trends)
            {
                sb.AppendLine(
                    $"| {trend.MetricName} | {trend.BaselineValue:N0} | {trend.PeakValue:N0} | {trend.PostCleanupValue:N0} | {trend.SlopePerStep:N2} | `{trend.Classification}` | {trend.Detail.Replace('|', '/')} |");
            }
        }

        return sb.ToString();
    }
}

public static class EnduranceDirectoryUnlockVerifier
{
    public static void AssertImmediatelyMovableAndDeletable(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentException("Directory path must not be empty.", nameof(directoryPath));
        }

        string fullPath = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Endurance unlock check expected existing directory: '{fullPath}'.");
        }

        string? parentDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            throw new InvalidOperationException($"Cannot verify rename/move/delete on root directory: '{fullPath}'.");
        }

        string dirName = Path.GetFileName(fullPath);
        string uniqueSuffix = Guid.NewGuid().ToString("N");
        string renamedPath = Path.Combine(parentDir, $"{dirName}.renamed.{uniqueSuffix}");
        string movedContainer = Path.Combine(parentDir, $"{dirName}.moved.{uniqueSuffix}");
        string movedPath = Path.Combine(movedContainer, dirName);

        try
        {
            Directory.Move(fullPath, renamedPath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Directory rename failed immediately (possible open handle lock or sharing violation, HRESULT 0x{ex.HResult:X8}): '{fullPath}' -> '{renamedPath}'.",
                ex);
        }

        try
        {
            Directory.CreateDirectory(movedContainer);
            Directory.Move(renamedPath, movedPath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Directory move failed immediately (possible open handle lock or sharing violation, HRESULT 0x{ex.HResult:X8}): '{renamedPath}' -> '{movedPath}'.",
                ex);
        }

        try
        {
            Directory.Delete(movedContainer, recursive: true);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Directory recursive delete failed immediately (possible open handle lock or sharing violation, HRESULT 0x{ex.HResult:X8}): '{movedContainer}'.",
                ex);
        }

        if (Directory.Exists(fullPath) || Directory.Exists(renamedPath) || Directory.Exists(movedPath) || Directory.Exists(movedContainer))
        {
            throw new InvalidOperationException(
                $"Directory paths remained present immediately after rename/move/delete: original='{fullPath}', renamed='{renamedPath}', moved='{movedPath}', container='{movedContainer}'.");
        }
    }
}
