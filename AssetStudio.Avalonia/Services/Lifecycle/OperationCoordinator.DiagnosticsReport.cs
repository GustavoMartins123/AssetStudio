#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Diagnostics;
using AssetStudio.Extensions;
using AssetStudio.UseCases;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed record DiagnosticReportSnapshotContext(
    WindowOptionsViewModel Options,
    bool LazyLoading,
    ISessionLogStore? SessionLogStore,
    UnexpectedErrorViewModel? UnexpectedErrors,
    UnreadableFilesViewModel? UnreadableFiles,
    string? ProjectRoot);

public sealed partial class OperationCoordinator
{
    public const int MaxSessionLogEntriesInReport = 250;

    public async Task ExportSanitizedDiagnosticReportAsync(
        IDialogService dialogService,
        string? suggestedExportFolder,
        Func<SanitizedDiagnosticReport> buildSnapshot,
        Action<string>? reportStatus = null,
        Func<bool>? isCancelledOrClosing = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(buildSnapshot);

        if (isCancelledOrClosing?.Invoke() == true)
        {
            return;
        }

        string suggestedFileName = string.Create(
            CultureInfo.InvariantCulture,
            $"assetstudio-diagnostics-{_clock.UtcNow:yyyyMMdd-HHmmss}.json");

        string? savePath = await dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: "Export Sanitized Diagnostic Report",
            suggestedFileName: suggestedFileName,
            defaultExtension: "json",
            suggestedStartDirectory: suggestedExportFolder,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("JSON diagnostic report (.json)", "*.json"),
                new FileTypeFilterSpec("Plain text diagnostic report (.txt)", "*.txt")
            },
            showOverwritePrompt: true));

        if (string.IsNullOrWhiteSpace(savePath) || isCancelledOrClosing?.Invoke() == true)
        {
            return;
        }

        reportStatus?.Invoke("Building sanitized diagnostic report...");

        var exportKey = ResourceAccessCoordinator.ExportFileKey(savePath);
        using OperationScope? scope = BeginOperationScope(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Export,
                Title = "Export Sanitized Diagnostic Report",
                Detail = Path.GetFileName(savePath),
                OperationKind = "export.diagnostics-report",
                CompletionStrategy = OperationCompletionStrategy.CommitIfCurrent,
                ResourceKeys = new[] { exportKey },
                CanCancel = false,
                Lane = ConcurrencyLane.Io,
                Priority = WorkPriority.Interactive,
                DiagnosticRedactor = static text => DiagnosticReportSanitizer.SanitizeText(text),
                ExternalCancellationToken = cancellationToken
            },
            cancellationToken);

        try
        {
            var effectiveToken = scope?.CancellationToken ?? cancellationToken;
            using IDisposable? exportLock = scope != null
                ? await scope.AcquireResourceLockAsync(exportKey, exclusive: true, effectiveToken).ConfigureAwait(false)
                : null;
            SanitizedDiagnosticReport report = buildSnapshot();
            bool asJson = !string.Equals(Path.GetExtension(savePath), ".txt", StringComparison.OrdinalIgnoreCase);

            DiagnosticReportExportResult result = await Task.Run(() =>
                DiagnosticReportUseCases.ExportReportToFile(report, savePath, asJson),
                effectiveToken);

            if (isCancelledOrClosing?.Invoke() == true)
            {
                scope?.MarkCancelled("Session closing after diagnostic report export.");
                return;
            }

            string fileName = Path.GetFileName(result.OutputPath);
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"Exported sanitized diagnostic report '{fileName}' ({result.EntryCount} entries, {result.RedactionCount} redactions).");
            reportStatus?.Invoke(summary);
            scope?.Complete(summary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            string safeError = DiagnosticReportSanitizer.SanitizeText(ex.Message);
            scope?.Fail(safeError);

            if (isCancelledOrClosing?.Invoke() == true)
            {
                return;
            }

            reportStatus?.Invoke($"Failed to export sanitized diagnostic report: {safeError}");
            await dialogService.ShowErrorAsync(
                "Export Sanitized Diagnostic Report",
                $"Could not save the diagnostic report:\n{safeError}");
        }
    }

    public SanitizedDiagnosticReport BuildSanitizedDiagnosticReportSnapshot(DiagnosticReportSnapshotContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Dictionary<string, string> activeSettings = CollectSafeActiveSettings(context.Options, context.LazyLoading);
        var (errorEntries, omittedErrors) = CollectRecentErrorEntries(context.SessionLogStore, context.UnexpectedErrors);
        var (unreadableEntries, operationDiagnostics) = CollectUnreadableFilesAndDiagnostics(context.UnreadableFiles);
        List<SanitizedPluginSummaryEntry> pluginSummaries = CollectInitializedPluginSummaries();

        DiagnosticSanitizationOptions sanitization = DiagnosticSanitizationOptions.CreateDefault(
            projectRootPath: context.ProjectRoot);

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

    private static Dictionary<string, string> CollectSafeActiveSettings(WindowOptionsViewModel options, bool lazyLoading)
    {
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
            ["LazyLoading"] = lazyLoading.ToString()
        };

        if (!string.IsNullOrWhiteSpace(options.SpecifyUnityVersion))
        {
            settings["SpecifyUnityVersion"] = options.SpecifyUnityVersion.Trim();
        }

        return settings;
    }

    private static (List<SanitizedDiagnosticErrorEntry> Entries, int OmittedCount) CollectRecentErrorEntries(
        ISessionLogStore? sessionLogStore,
        UnexpectedErrorViewModel? unexpected)
    {
        var entries = new List<SanitizedDiagnosticErrorEntry>();
        int omittedCount = 0;

        if (sessionLogStore is not null)
        {
            omittedCount += AppendSessionLogEntries(sessionLogStore, LoggerEvent.Error, "Error", entries);
            omittedCount += AppendSessionLogEntries(sessionLogStore, LoggerEvent.Warning, "Warning", entries);
        }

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

    private static int AppendSessionLogEntries(
        ISessionLogStore sessionLogStore,
        LoggerEvent loggerEvent,
        string severity,
        List<SanitizedDiagnosticErrorEntry> entries)
    {
        string[] messages = sessionLogStore.GetMessages(loggerEvent);
        int start = Math.Max(0, messages.Length - MaxSessionLogEntriesInReport);

        for (int i = start; i < messages.Length; i++)
        {
            string msg = messages[i];
            if (string.IsNullOrWhiteSpace(msg))
            {
                continue;
            }

            entries.Add(new SanitizedDiagnosticErrorEntry(
                TimestampUtc: null,
                Source: "SessionLogger",
                Severity: severity,
                Message: ExtractFirstLine(msg),
                Details: msg));
        }

        return start;
    }

    private static (List<SanitizedUnreadableFileEntry> UnreadableFiles, List<AssetDiagnostic> OperationDiagnostics)
        CollectUnreadableFilesAndDiagnostics(UnreadableFilesViewModel? unreadableVm)
    {
        var unreadable = new List<SanitizedUnreadableFileEntry>();
        var diagnostics = new List<AssetDiagnostic>();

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
        PluginRuntimeManager? manager = TryGetInitializedPluginRuntimeManager();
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
