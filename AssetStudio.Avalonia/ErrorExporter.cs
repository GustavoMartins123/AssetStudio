#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using Avalonia.Controls;

namespace AssetStudio.Avalonia
{
    internal static class ErrorExporter
    {
        internal static string FormatErrorReport(IReadOnlyList<string> loadErrors, DateTime? timestamp = null)
        {
            ArgumentNullException.ThrowIfNull(loadErrors);

            var effectiveTime = timestamp ?? DateTime.Now;
            var sb = new StringBuilder(256 + loadErrors.Count * 64);
            sb.AppendLine("AssetStudio error report");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Created at: {effectiveTime:yyyy-MM-dd HH:mm:ss}"));
            sb.AppendLine();
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Logged errors ({loadErrors.Count})"));
            sb.AppendLine(new string('=', 80));

            for (var i = 0; i < loadErrors.Count; i++)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[{i + 1}]"));
                sb.AppendLine(loadErrors[i]);
                sb.AppendLine();
            }

            return sb.ToString();
        }

        internal static async Task<bool> ExportErrorLogAsync(
            IDialogService dialogService,
            ISessionLogStore logStore,
            Action<string> statusUpdate,
            IUiDispatcher? uiDispatcher = null,
            IFileSystemService? fileSystem = null,
            IClock? clock = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(logStore);
            return await ExportErrorLogAsync(
                dialogService,
                () => logStore.GetMessages(LoggerEvent.Error),
                statusUpdate,
                uiDispatcher,
                fileSystem,
                clock,
                cancellationToken).ConfigureAwait(false);
        }

        internal static async Task<bool> ExportErrorLogAsync(
            IDialogService dialogService,
            Func<IReadOnlyList<string>> getErrors,
            Action<string> statusUpdate,
            IUiDispatcher? uiDispatcher = null,
            IFileSystemService? fileSystem = null,
            IClock? clock = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(dialogService);
            ArgumentNullException.ThrowIfNull(getErrors);
            ArgumentNullException.ThrowIfNull(statusUpdate);

            var dispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
            var fs = fileSystem ?? SystemFileSystemService.Instance;
            var time = clock ?? SystemClock.Instance;

            var loadErrors = getErrors();
            if (loadErrors == null || loadErrors.Count == 0)
            {
                dispatcher.Post(() => statusUpdate("No errors logged to export."));
                return false;
            }

            var errorReportPath = await dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
                title: "Save error log",
                suggestedFileName: "errors.txt",
                defaultExtension: "txt",
                showOverwritePrompt: true)).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(errorReportPath))
            {
                return false;
            }

            dispatcher.Post(() => statusUpdate("Exporting error log..."));

            try
            {
                var content = FormatErrorReport(loadErrors, time.Now);
                await fs.WriteAllTextAsync(errorReportPath, content, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                dispatcher.Post(() => statusUpdate($"Error log saved to {Path.GetFileName(errorReportPath)}."));
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: errorReportPath);
                var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                var detail = $"Failed to save error log [{classified.Code}]: {compact}";
                if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                {
                    using (GUILogger.SuppressInteractivePresentation())
                    {
                        Logger.Warning(detail);
                    }
                    DiagnosticExceptionClassifier.MarkRecorded(ex);
                }
                dispatcher.Post(() => statusUpdate(detail));
                return false;
            }
        }

        internal static Task ExportErrorLog(Window window, GUILogger logger, Action<string> statusUpdate)
        {
            ArgumentNullException.ThrowIfNull(window);
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(statusUpdate);

            return ExportErrorLogAsync(
                new AvaloniaDialogService(window),
                logger,
                statusUpdate,
                AvaloniaUiDispatcher.Instance,
                SystemFileSystemService.Instance,
                SystemClock.Instance);
        }
    }
}
