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
using AssetStudio.Performance;
using AssetStudio.UseCases;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed record DiagnosticReportSnapshotContext(
    WindowOptionsViewModel Options,
    bool LazyLoading,
    ISessionLogStore? SessionLogStore,
    UnexpectedErrorViewModel? UnexpectedErrors,
    UnreadableFilesViewModel? UnreadableFiles,
    string? ProjectRoot,
    Func<bool, PerformanceMetricSnapshot>? PerformanceSnapshotProvider = null);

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
            string safeError = DiagnosticReportSanitizer.SanitizeText(DiagnosticExceptionClassifier.FormatCompactSummary(ex));
            scope?.Fail(ex, safeError);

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
        var (unreadableEntries, operationDiagnostics) = CollectUnreadableFilesAndDiagnostics(context.UnreadableFiles);
        var (errorEntries, omittedErrors) = CollectRecentErrorEntries(context.SessionLogStore, context.UnexpectedErrors, context.UnreadableFiles);
        List<SanitizedPluginSummaryEntry> pluginSummaries = CollectInitializedPluginSummaries();

        DiagnosticSanitizationOptions sanitization = DiagnosticSanitizationOptions.CreateDefault(
            projectRootPath: context.ProjectRoot);

        PerformanceRegressionReport? performanceMetrics = PerformanceMetricsHub.Default.IsDetailedCollectionEnabled
            ? PerformanceReportExporter.CreateReport(
                CapturePerformanceSnapshotForReport(context),
                AppVersionInfo.FullBuildVersion)
            : null;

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
            PluginSummaries = pluginSummaries,
            PerformanceMetrics = performanceMetrics
        };

        return DiagnosticReportUseCases.BuildReport(input, sanitization);
    }

    private PerformanceMetricSnapshot CapturePerformanceSnapshotForReport(DiagnosticReportSnapshotContext context)
    {
        if (context.PerformanceSnapshotProvider != null)
        {
            return context.PerformanceSnapshotProvider(true);
        }

        var sessionScope = ProjectSessionScope;
        var appScope = sessionScope?.ApplicationScope;

        using var sampler = new PerformanceDiagnosticsSampler(
            sessionsProvider: () => CaptureReportSessionSources(sessionScope, appScope),
            adaptiveMemoryProvider: appScope != null ? () => appScope.AdaptiveMemory : null,
            memoryBudgetProvider: appScope != null ? () => appScope.MemoryBudget : null,
            gpuTelemetryHubProvider: appScope != null ? () => appScope.GpuMemoryTelemetryHub : null,
            sharedDevicePoolProvider: appScope != null ? () => appScope.SharedPreviewDevicePool : null,
            pendingThumbnailWritesProvider: appScope != null ? () => appScope.AdaptiveMemoryBridge.GetPendingThumbnailWriteCount() : null,
            taskCenter: appScope?.TaskCenterService);

        return sampler.CaptureSnapshot(includeOsProbes: true);
    }

    private static IReadOnlyList<PerformanceSessionMetricsSource> CaptureReportSessionSources(
        ProjectSessionScope? sessionScope,
        ApplicationScope? appScope)
    {
        if (appScope != null)
        {
            var activeSessions = appScope.ActiveSessionRegistry.GetSnapshot();
            if (activeSessions.Count > 0)
            {
                var result = new List<PerformanceSessionMetricsSource>(activeSessions.Count);
                for (int i = 0; i < activeSessions.Count; i++)
                {
                    var session = activeSessions[i];
                    if (session.IsTearingDownOrDisposed)
                    {
                        continue;
                    }

                    result.Add(new PerformanceSessionMetricsSource(
                        AssetsManager: session.AssetsManager,
                        IndexArena: session.ProjectIndex?.Arena,
                        SqliteIndexCache: session.SqliteIndexCache));
                }

                if (result.Count > 0)
                {
                    return result;
                }
            }
        }

        if (sessionScope != null && !sessionScope.IsTearingDownOrDisposed)
        {
            return new[]
            {
                new PerformanceSessionMetricsSource(
                    AssetsManager: sessionScope.AssetsManager,
                    IndexArena: sessionScope.ProjectIndex?.Arena,
                    SqliteIndexCache: sessionScope.SqliteIndexCache)
            };
        }

        return Array.Empty<PerformanceSessionMetricsSource>();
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

    private sealed record KnownLoadFailure(
        string NormalizedFilePath,
        string? FileName,
        string? Code,
        string? NormalizedMessage,
        AssetDiagnosticSeverity? Severity);

    private static readonly StringComparison LoadFailurePathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static (List<SanitizedDiagnosticErrorEntry> Entries, int OmittedCount) CollectRecentErrorEntries(
        ISessionLogStore? sessionLogStore,
        UnexpectedErrorViewModel? unexpected,
        UnreadableFilesViewModel? unreadableVm)
    {
        var entries = new List<SanitizedDiagnosticErrorEntry>();
        int omittedCount = 0;

        List<KnownLoadFailure>? knownLoadFailures = BuildKnownLoadFailures(unreadableVm);

        if (sessionLogStore is not null)
        {
            omittedCount += AppendSessionLogEntries(sessionLogStore, LoggerEvent.Error, "Error", entries, knownLoadFailures);
            omittedCount += AppendSessionLogEntries(sessionLogStore, LoggerEvent.Warning, "Warning", entries, knownLoadFailures);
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

    private static List<KnownLoadFailure>? BuildKnownLoadFailures(UnreadableFilesViewModel? unreadableVm)
    {
        if (unreadableVm is null)
        {
            return null;
        }

        var known = new List<KnownLoadFailure>();
        IReadOnlyList<AssetDiagnostic> publishedFailures = unreadableVm.PublishedFailures;
        for (int i = 0; i < publishedFailures.Count; i++)
        {
            AssetDiagnostic diag = publishedFailures[i];
            if (string.IsNullOrWhiteSpace(diag.FilePath))
            {
                continue;
            }

            string? code = string.IsNullOrWhiteSpace(diag.Code) ? null : diag.Code.Trim();
            string? message = string.IsNullOrWhiteSpace(diag.Message) ? null : NormalizeTextForComparison(diag.Message);
            if (code is null && message is null)
            {
                continue;
            }

            string normalizedPath = NormalizePathForComparison(diag.FilePath);
            string? fileName = Path.GetFileName(normalizedPath);
            known.Add(new KnownLoadFailure(
                NormalizedFilePath: normalizedPath,
                FileName: string.IsNullOrEmpty(fileName) ? null : fileName,
                Code: code,
                NormalizedMessage: message,
                Severity: diag.Severity));
        }

        if (publishedFailures.Count == 0)
        {
            IReadOnlyList<UnreadableFileEntry> vmEntries = unreadableVm.Entries;
            for (int i = 0; i < vmEntries.Count; i++)
            {
                UnreadableFileEntry entry = vmEntries[i];
                string rawPath = !string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : entry.DisplayPath;
                if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(entry.Details))
                {
                    continue;
                }

                string normalizedPath = NormalizePathForComparison(rawPath);
                string? fileName = Path.GetFileName(normalizedPath);
                known.Add(new KnownLoadFailure(
                    NormalizedFilePath: normalizedPath,
                    FileName: string.IsNullOrEmpty(fileName) ? null : fileName,
                    Code: null,
                    NormalizedMessage: NormalizeTextForComparison(entry.Details),
                    Severity: null));
            }
        }

        return known.Count > 0 ? known : null;
    }

    private static int AppendSessionLogEntries(
        ISessionLogStore sessionLogStore,
        LoggerEvent loggerEvent,
        string severity,
        List<SanitizedDiagnosticErrorEntry> entries,
        List<KnownLoadFailure>? knownLoadFailures)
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

            string trimmed = msg.Trim();
            if (knownLoadFailures is not null && MatchesKnownLoadFailure(trimmed, severity, knownLoadFailures))
            {
                continue;
            }

            entries.Add(new SanitizedDiagnosticErrorEntry(
                TimestampUtc: null,
                Source: "SessionLogger",
                Severity: severity,
                Message: ExtractFirstLine(trimmed),
                Details: msg));
        }

        return start;
    }

    private static bool MatchesKnownLoadFailure(
        string trimmedMessage,
        string severity,
        List<KnownLoadFailure> knownLoadFailures)
    {
        string normalizedText = NormalizeTextForComparison(trimmedMessage);
        string normalizedPathText = normalizedText.Replace('\\', '/');

        for (int i = 0; i < knownLoadFailures.Count; i++)
        {
            KnownLoadFailure known = knownLoadFailures[i];
            if (known.Severity.HasValue
                && !string.Equals(severity, known.Severity.Value.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool pathMatches = ContainsBoundedToken(normalizedPathText, known.NormalizedFilePath, LoadFailurePathComparison)
                || (known.FileName is not null
                    && !string.Equals(known.FileName, known.NormalizedFilePath, LoadFailurePathComparison)
                    && ContainsBoundedToken(normalizedPathText, known.FileName, LoadFailurePathComparison));
            if (!pathMatches)
            {
                continue;
            }

            bool codeMatches = known.Code is not null
                && ContainsCodeToken(normalizedText, known.Code);
            bool messageMatches = known.NormalizedMessage is not null
                && normalizedText.Contains(known.NormalizedMessage, StringComparison.Ordinal);
            if (codeMatches || messageMatches)
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePathForComparison(string path)
    {
        string normalized = path.Trim().Replace('\\', '/');
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }

    private static string NormalizeTextForComparison(string text)
        => text.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static bool ContainsBoundedToken(string text, string token, StringComparison comparison)
    {
        if (token.Length == 0 || text.Length < token.Length)
        {
            return false;
        }

        int searchStart = 0;
        while (searchStart <= text.Length - token.Length)
        {
            int idx = text.IndexOf(token, searchStart, comparison);
            if (idx < 0)
            {
                return false;
            }

            bool leftOk = idx == 0 || !IsPathTokenChar(text[idx - 1]);
            int end = idx + token.Length;
            bool rightOk = end == text.Length || !IsPathTokenChar(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            searchStart = idx + 1;
        }

        return false;
    }

    private static bool ContainsCodeToken(string text, string code)
    {
        if (code.Length == 0 || text.Length < code.Length)
        {
            return false;
        }

        int searchStart = 0;
        while (searchStart <= text.Length - code.Length)
        {
            int idx = text.IndexOf(code, searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            bool leftOk = idx == 0 || !IsCodeTokenChar(text[idx - 1]);
            int end = idx + code.Length;
            bool rightOk = end == text.Length || !IsCodeTokenChar(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            searchStart = idx + 1;
        }

        return false;
    }

    private static bool IsPathTokenChar(char ch)
        => char.IsLetterOrDigit(ch) || ch is '/' or '_' or '-' or '.';

    private static bool IsCodeTokenChar(char ch)
        => char.IsLetterOrDigit(ch) || ch == '_';

    private static (List<SanitizedUnreadableFileEntry> UnreadableFiles, List<AssetDiagnostic> OperationDiagnostics)
        CollectUnreadableFilesAndDiagnostics(UnreadableFilesViewModel? unreadableVm)
    {
        var unreadable = new List<SanitizedUnreadableFileEntry>();
        var diagnostics = new List<AssetDiagnostic>();

        if (unreadableVm is null)
        {
            return (unreadable, diagnostics);
        }

        var seenUnreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<AssetDiagnostic> publishedFailures = unreadableVm.PublishedFailures;
        if (publishedFailures is { Count: > 0 })
        {
            for (int i = 0; i < publishedFailures.Count; i++)
            {
                AssetDiagnostic diag = publishedFailures[i];
                diagnostics.Add(diag);
                if (!string.IsNullOrWhiteSpace(diag.FilePath))
                {
                    string dedupeKey = $"{diag.FilePath}|{diag.Code}|{diag.Message}";
                    if (seenUnreadable.Add(dedupeKey))
                    {
                        unreadable.Add(new SanitizedUnreadableFileEntry(
                            FilePath: diag.FilePath,
                            Reason: UnreadableFilesViewModel.ReasonFor(diag.Code),
                            Code: diag.Code,
                            Details: diag.Message));
                    }
                }
            }
        }
        else if (unreadableVm.Entries is { Count: > 0 } vmEntries)
        {
            for (int i = 0; i < vmEntries.Count; i++)
            {
                UnreadableFileEntry entry = vmEntries[i];
                string path = !string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : entry.DisplayPath;
                string dedupeKey = $"{path}|{entry.Reason}|{entry.Details}";
                if (seenUnreadable.Add(dedupeKey))
                {
                    unreadable.Add(new SanitizedUnreadableFileEntry(
                        FilePath: path,
                        Reason: entry.Reason,
                        Code: null,
                        Details: entry.Details));
                }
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
