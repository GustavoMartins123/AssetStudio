#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Diagnostics;
using AssetStudio.Extensions;
using AssetStudio.UseCases;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int MaxSessionLogEntriesInReport = 250;

    internal async Task ExportSanitizedDiagnosticReportCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        string suggestedFileName = string.Create(
            CultureInfo.InvariantCulture,
            $"assetstudio-diagnostics-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");

        string? savePath = await ViewModel.DialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: "Export Sanitized Diagnostic Report",
            suggestedFileName: suggestedFileName,
            defaultExtension: "json",
            suggestedStartDirectory: appSettings.ExportFolderPath,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("JSON diagnostic report (.json)", "*.json"),
                new FileTypeFilterSpec("Plain text diagnostic report (.txt)", "*.txt")
            },
            showOverwritePrompt: true));

        if (string.IsNullOrWhiteSpace(savePath) || IsWindowClosingOrClosed)
        {
            return;
        }

        StatusStripUpdate("Building sanitized diagnostic report...");

        try
        {
            SanitizedDiagnosticReport report = BuildSanitizedDiagnosticReportSnapshot();
            bool asJson = !string.Equals(Path.GetExtension(savePath), ".txt", StringComparison.OrdinalIgnoreCase);

            DiagnosticReportExportResult result = await Task.Run(() =>
                DiagnosticReportUseCases.ExportReportToFile(report, savePath, asJson));

            if (IsWindowClosingOrClosed)
            {
                return;
            }

            string fileName = Path.GetFileName(result.OutputPath);
            StatusStripUpdate(string.Create(
                CultureInfo.InvariantCulture,
                $"Exported sanitized diagnostic report '{fileName}' ({result.EntryCount} entries, {result.RedactionCount} redactions)."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (IsWindowClosingOrClosed)
            {
                return;
            }

            string safeError = DiagnosticReportSanitizer.SanitizeText(ex.Message);
            StatusStripUpdate($"Failed to export sanitized diagnostic report: {safeError}");
            await ViewModel.DialogService.ShowErrorAsync(
                "Export Sanitized Diagnostic Report",
                $"Could not save the diagnostic report:\n{safeError}");
        }
    }

    internal SanitizedDiagnosticReport BuildSanitizedDiagnosticReportSnapshot()
    {
        var activeSettings = CollectSafeActiveSettings();
        var (errorEntries, omittedErrors) = CollectRecentErrorEntries();
        var (unreadableEntries, operationDiagnostics) = CollectUnreadableFilesAndDiagnostics();
        var pluginSummaries = CollectInitializedPluginSummaries();

        string? projectRoot = !string.IsNullOrWhiteSpace(projectContext?.Project.ProjectRoot)
            ? projectContext.Project.ProjectRoot
            : (!string.IsNullOrWhiteSpace(appSettings.ProjectRoot) ? appSettings.ProjectRoot : null);

        var sanitization = DiagnosticSanitizationOptions.CreateDefault(projectRootPath: projectRoot);
        var input = new DiagnosticReportInput
        {
            AppVersion = AppVersionInfo.FullBuildVersion,
            OperatingSystem = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            Runtime = RuntimeInformation.FrameworkDescription,
            ActiveSettings = activeSettings,
            ErrorEntries = errorEntries,
            OmittedErrorCount = omittedErrors,
            OperationDiagnostics = operationDiagnostics,
            UnreadableFiles = unreadableEntries,
            PluginSummaries = pluginSummaries
        };

        return DiagnosticReportUseCases.BuildReport(input, sanitization);
    }

    private Dictionary<string, string> CollectSafeActiveSettings()
    {
        WindowOptionsViewModel options = ViewModel.Options;
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DisplayAll"] = options.DisplayAll.ToString(),
            ["DisplayInfo"] = options.DisplayInfo.ToString(),
            ["EnablePreview"] = options.EnablePreview.ToString(),
            ["UseDiskDecompressionCache"] = options.UseDiskDecompressionCache.ToString(),
            ["AutoLoadCatalogDependencies"] = options.AutoLoadCatalogDependencies.ToString(),
            ["AutoLoadExternalDependencies"] = options.AutoLoadExternalDependencies.ToString(),
            ["ShowErrorMessage"] = options.ShowErrorMessage.ToString(),
            ["SelectedTheme"] = options.SelectedTheme.ToString(),
            ["LazyLoading"] = assetsManager.LazyLoading.ToString()
        };

        if (!string.IsNullOrWhiteSpace(options.SpecifyUnityVersion))
        {
            settings["SpecifyUnityVersion"] = options.SpecifyUnityVersion.Trim();
        }

        return settings;
    }

    private (List<SanitizedDiagnosticErrorEntry> Entries, int OmittedCount) CollectRecentErrorEntries()
    {
        var entries = new List<SanitizedDiagnosticErrorEntry>();
        int omittedCount = 0;

        string[] loggedErrors = logger.GetMessages(LoggerEvent.Error);
        int errorStart = Math.Max(0, loggedErrors.Length - MaxSessionLogEntriesInReport);
        if (errorStart > 0)
        {
            omittedCount += errorStart;
        }

        for (int i = errorStart; i < loggedErrors.Length; i++)
        {
            string msg = loggedErrors[i];
            if (string.IsNullOrWhiteSpace(msg))
            {
                continue;
            }

            entries.Add(new SanitizedDiagnosticErrorEntry(
                TimestampUtc: null,
                Source: "SessionLogger",
                Severity: "Error",
                Message: ExtractFirstLine(msg),
                Details: msg));
        }

        string[] loggedWarnings = logger.GetMessages(LoggerEvent.Warning);
        int warningStart = Math.Max(0, loggedWarnings.Length - MaxSessionLogEntriesInReport);
        if (warningStart > 0)
        {
            omittedCount += warningStart;
        }

        for (int i = warningStart; i < loggedWarnings.Length; i++)
        {
            string msg = loggedWarnings[i];
            if (string.IsNullOrWhiteSpace(msg))
            {
                continue;
            }

            entries.Add(new SanitizedDiagnosticErrorEntry(
                TimestampUtc: null,
                Source: "SessionLogger",
                Severity: "Warning",
                Message: ExtractFirstLine(msg),
                Details: msg));
        }

        UnexpectedErrorViewModel unexpected = ViewModel.UnexpectedErrors;
        if (unexpected is { HasErrors: true })
        {
            IReadOnlyList<UnexpectedErrorEntry> unexpectedEntries = unexpected.EntriesSnapshot;
            for (int i = 0; i < unexpectedEntries.Count; i++)
            {
                UnexpectedErrorEntry item = unexpectedEntries[i];
                DateTime utcTime = item.OccurredAt.Kind == DateTimeKind.Local
                    ? item.OccurredAt.ToUniversalTime()
                    : DateTime.SpecifyKind(item.OccurredAt, DateTimeKind.Utc);
                entries.Add(new SanitizedDiagnosticErrorEntry(
                    TimestampUtc: new DateTimeOffset(utcTime),
                    Source: item.Source,
                    Severity: "Error",
                    Message: ExtractFirstLine(item.Details),
                    Details: item.Details));
            }

            omittedCount += unexpected.OmittedCount;
        }

        return (entries, omittedCount);
    }

    private (List<SanitizedUnreadableFileEntry> UnreadableFiles, List<AssetDiagnostic> OperationDiagnostics)
        CollectUnreadableFilesAndDiagnostics()
    {
        var unreadable = new List<SanitizedUnreadableFileEntry>();
        var diagnostics = new List<AssetDiagnostic>();

        UnreadableFilesViewModel? unreadableVm = ViewModel.UnreadableFiles;
        if (unreadableVm is null)
        {
            return (unreadable, diagnostics);
        }

        IReadOnlyList<AssetDiagnostic> publishedFailures = unreadableVm.PublishedFailures;
        if (publishedFailures is { Count: > 0 })
        {
            for (int i = 0; i < publishedFailures.Count; i++)
            {
                AssetDiagnostic diag = publishedFailures[i];
                diagnostics.Add(diag);
                if (!string.IsNullOrWhiteSpace(diag.FilePath))
                {
                    unreadable.Add(new SanitizedUnreadableFileEntry(
                        FilePath: diag.FilePath,
                        Reason: UnreadableFilesViewModel.ReasonFor(diag.Code),
                        Code: diag.Code,
                        Details: diag.Message));
                }
            }
        }
        else if (unreadableVm.Entries is { Count: > 0 } vmEntries)
        {
            for (int i = 0; i < vmEntries.Count; i++)
            {
                UnreadableFileEntry entry = vmEntries[i];
                unreadable.Add(new SanitizedUnreadableFileEntry(
                    FilePath: !string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : entry.DisplayPath,
                    Reason: entry.Reason,
                    Code: null,
                    Details: entry.Details));
            }
        }

        return (unreadable, diagnostics);
    }

    private List<SanitizedPluginSummaryEntry> CollectInitializedPluginSummaries()
    {
        PluginRuntimeManager? manager;
        lock (_pluginRuntimeLock)
        {
            manager = !_pluginRuntimeDisposed ? _pluginRuntimeManager : null;
        }

        var summaries = new List<SanitizedPluginSummaryEntry>();
        if (manager is null)
        {
            return summaries;
        }

        IReadOnlyList<PluginRuntimeEntry> entries = manager.GetEntries();
        for (int i = 0; i < entries.Count; i++)
        {
            PluginRuntimeEntry entry = entries[i];
            summaries.Add(new SanitizedPluginSummaryEntry(
                PluginId: entry.PluginId,
                Name: entry.Name,
                Version: entry.Version,
                Origin: entry.Origin.ToString(),
                Status: entry.Status.ToString(),
                IsEnabled: entry.IsEnabled,
                LastFaultCode: entry.LastFault?.Code,
                LastFaultMessage: entry.LastFault?.Message));
        }

        return summaries;
    }

    private static string ExtractFirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return string.Empty;
    }
}
