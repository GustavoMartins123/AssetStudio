#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private static readonly UTF8Encoding ComputeExportUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private void ShowComputeShaderPreview(AssetItem assetItem, AssetStudio.Object asset)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ClearComputeShaderPreview();
        PreviewSession.ActivateSurface(
            PreviewSurfaceKind.ComputeShader,
            assetItem,
            isLoading: true,
            loadingStatusText: $"Inspecting ComputeShader: {assetItem.Name}...");
        TextPreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        StatusStripUpdate($"Inspecting ComputeShader: {assetItem.Name}...");

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var report = ComputeShaderInspector.TryInspect(asset);
                token.ThrowIfCancellationRequested();

                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(requestId, previewVersion, token)
                        || !ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        return;
                    }

                    PreviewSession.ShowComputeShaderPreview(
                        assetItem,
                        report,
                        copyTextAction: CopyComputeShaderTextToClipboard,
                        exportFileAction: ExportComputeShaderFileAsync);

                    TextPreviewBox.IsVisible = false;
                    PreviewLabel.IsVisible = false;

                    string summary = report.Success
                        ? (report.IsIncludeOnly
                            ? $"ComputeShader loaded (include-only): {report.Name}"
                            : $"ComputeShader loaded: {report.Name} ({report.Variants.Count} platform(s), {report.TotalUniqueVariantCount} variant(s))")
                        : $"ComputeShader loaded with parse errors: {report.Name}";
                    StatusStripUpdate(summary);
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"ComputeShader inspection failed for {assetItem.Name}: {ex}");
                var errorReport = new ComputeShaderInspectionReport(
                    Success: false,
                    Name: assetItem.Name,
                    UnityVersion: asset.version ?? Array.Empty<int>(),
                    EffectiveUnityVersion: asset.version ?? Array.Empty<int>(),
                    ParsedWithTypeTreeFallback: false,
                    BytesConsumed: 0L,
                    TotalPayloadBytes: 0L,
                    TrailingBytes: 0L,
                    Variants: Array.Empty<ComputeShaderVariantReport>(),
                    Diagnostics:
                    [
                        new ComputeShaderDiagnostic(
                            ComputeShaderDiagnosticSeverity.Error,
                            "ComputeShaderInspectionException",
                            ex.Message)
                    ]);

                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(requestId, previewVersion, token)
                        || !ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        return;
                    }

                    PreviewSession.ShowComputeShaderPreview(
                        assetItem,
                        errorReport,
                        copyTextAction: CopyComputeShaderTextToClipboard,
                        exportFileAction: ExportComputeShaderFileAsync);
                    TextPreviewBox.IsVisible = false;
                    PreviewLabel.IsVisible = false;
                    StatusStripUpdate($"ComputeShader preview error: {ex.Message}");
                });
            }
        }, token);
    }

    private void CopyComputeShaderTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _ = CopyComputeShaderTextToClipboardAsync(text);
    }

    private async Task CopyComputeShaderTextToClipboardAsync(string text)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (await ViewModel.DialogService.CopyTextToClipboardAsync(text))
        {
            StatusStripUpdate("Copied ComputeShader text to clipboard.");
        }
    }

    private async Task ExportComputeShaderFileAsync(string suggestedFileName, string content)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var savePath = await ViewModel.DialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: "Export Reconstructed ComputeShader",
            suggestedFileName: suggestedFileName,
            defaultExtension: "compute",
            suggestedStartDirectory: appSettings.ExportFolderPath,
            fileTypeFilters:
            [
                new FileTypeFilterSpec("Unity Compute Shader (.compute)", "*.compute"),
                new FileTypeFilterSpec("HLSL Shader (.hlsl)", "*.hlsl"),
                new FileTypeFilterSpec("All files", "*.*")
            ]));

        if (string.IsNullOrWhiteSpace(savePath) || IsWindowClosingOrClosed)
        {
            return;
        }

        await File.WriteAllTextAsync(savePath, content, ComputeExportUtf8NoBom).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() =>
        {
            var dir = Path.GetDirectoryName(savePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                SaveExportFolder(dir);
            }
            StatusStripUpdate($"Exported ComputeShader to {savePath}");
        });
    }
}
