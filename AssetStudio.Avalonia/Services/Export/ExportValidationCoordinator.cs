using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Export;

public readonly record struct ExportValidationResult(bool IsValid, string? Message)
{
    public static ExportValidationResult Ok() => new(true, null);

    public static ExportValidationResult Invalid(string message) => new(false, message);
}

public sealed class ExportValidationCoordinator
{
    public ExportValidationResult ValidateExportableAssets(
        IReadOnlyList<AssetItem>? items,
        string emptyMessage = "No exportable assets loaded")
    {
        return items is { Count: > 0 }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid(emptyMessage);
    }

    public ExportValidationResult ValidateAssetListForXml(IReadOnlyList<AssetItem>? items)
    {
        return items is { Count: > 0 }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid("No assets to export.");
    }

    public ExportValidationResult ValidateArenaIndices(
        int[]? arenaIndices,
        string emptyMessage = "No exportable assets loaded")
    {
        return arenaIndices is { Length: > 0 }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid(emptyMessage);
    }

    public ExportValidationResult ValidateSceneNodesForSplitExport(
        IReadOnlyList<GameObjectNode>? nodes,
        string emptyMessage = "No Objects available for export")
    {
        return nodes is { Count: > 0 }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid(emptyMessage);
    }

    public ExportValidationResult ValidateGameObjectsForMergeExport(IReadOnlyList<GameObject>? gameObjects)
    {
        return gameObjects is { Count: > 0 }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid("No Object selected for export.");
    }

    public ExportValidationResult ValidateOutputFolder(string? folderPath)
    {
        return !string.IsNullOrWhiteSpace(folderPath)
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid("Export folder was not selected.");
    }

    public ExportValidationResult ValidateOutputFilePath(string? filePath)
    {
        return !string.IsNullOrWhiteSpace(filePath)
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid("Export file path was not selected.");
    }

    public ExportValidationResult ValidateAnimationClipSelection(IReadOnlyList<AssetItem>? selectedAssets)
    {
        return BatchAnimationExportHelper.CanExportSelectionWithAnimationClips(selectedAssets)
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid(
                "Select a model (Animator, Mesh, Avatar, SkinnedMeshRenderer, or GameObject) and AnimationClips, or select multiple AnimationClips.");
    }

    public ExportValidationResult ValidatePreviewModelTarget(
        PreviewModelExportTarget? target,
        string emptyMessage = "No 3D model is currently active in Preview to export.")
    {
        return target is { IsValid: true }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid(emptyMessage);
    }

    public ExportValidationResult ValidateObjectExportSelection(IReadOnlyList<AssetItem>? selected)
    {
        return selected is { Count: > 0 }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid("Select one or more objects in Scene Hierarchy or Asset List.");
    }

    public ExportValidationResult ValidateErrorLogMessages(IReadOnlyList<string>? loggedErrors)
    {
        return loggedErrors is { Count: > 0 }
            ? ExportValidationResult.Ok()
            : ExportValidationResult.Invalid("No errors logged to export.");
    }

    public bool IsValidMeshForExport(Mesh? mesh)
    {
        if (mesh == null)
        {
            return false;
        }

        mesh.EnsureProcessed();
        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
        {
            Logger.Info($"Skipping empty 0-vertex mesh '{mesh.m_Name}' (PathID: {mesh.m_PathID}).");
            return false;
        }

        return true;
    }

    public bool ShouldOpenFolderAfterExport(
        ExportOptionsState options,
        bool wasCancelled,
        int exportedCount,
        string? folderPath)
    {
        return options.OpenAfterExport
            && !wasCancelled
            && exportedCount > 0
            && !string.IsNullOrEmpty(folderPath);
    }

    public static void TryDeletePartialExport(string filePath)
        => AssetExportService.TryDeletePartialExport(filePath);

    public void ClearCurrentExport(string? savePath)
    {
        if (!string.IsNullOrEmpty(savePath))
        {
            AssetExportService.ClearCurrentExport(savePath);
        }
    }

    public void WriteCurrentExportMarker(string currentExportPath, AssetItem asset, int index, int count)
        => AssetExportService.WriteCurrentExport(currentExportPath, asset, index, count);

    public void WriteMergedModelCurrentExportMarker(string? exportFolder, string exportFile, int objectCount)
    {
        if (string.IsNullOrEmpty(exportFolder))
        {
            return;
        }

        var currentExportPath = Path.Combine(exportFolder, "export-current.txt");
        Directory.CreateDirectory(exportFolder);
        var markerDirectory = Path.GetDirectoryName(currentExportPath);
        if (!string.IsNullOrEmpty(markerDirectory))
        {
            Directory.CreateDirectory(markerDirectory);
        }

        File.WriteAllText(
            currentExportPath,
            $"Exporting merged model{Environment.NewLine}" +
            $"Name: {Path.GetFileName(exportFile)}{Environment.NewLine}" +
            $"Objects: {objectCount}{Environment.NewLine}",
            Encoding.UTF8);
    }

    public string? WriteErrorReport(
        string savePath,
        IReadOnlyList<string> exportErrors,
        IReadOnlyList<string>? loggedErrors)
        => AssetExportService.WriteErrorReport(savePath, exportErrors, loggedErrors);

    public string FormatBulkExportSummary(BulkExportSummary summary, string? errorReportPath = null)
        => AssetExportService.FormatBulkExportStatusSummary(summary, errorReportPath);

    public string FormatSplitObjectsSummary(SplitObjectsExportSummary summary, string? errorReportPath = null)
        => AssetExportService.FormatSplitObjectsStatusSummary(
            summary.Exported,
            summary.Failed,
            errorReportPath,
            summary.WasCancelled);

    public string FormatXmlExportSummary(int exportedCount)
        => $"Finished exporting asset list to XML with {exportedCount} items.";

    public string FormatExtractionSummary(int extractedCount)
        => $"Finished extracting {extractedCount} files.";

    public string FormatErrorLogSavedStatus(string errorReportPath)
        => $"Error log saved to {Path.GetFileName(errorReportPath)}.";

    public string FormatAnimatorClipsSuccessStatus(
        string? exportedPrimaryFile,
        string targetDisplayName,
        int exportedFileCount)
    {
        var primaryFileName = !string.IsNullOrWhiteSpace(exportedPrimaryFile)
            ? Path.GetFileName(exportedPrimaryFile)
            : targetDisplayName;
        var splitSuffix = exportedFileCount > 1
            ? $" (+ {exportedFileCount - 1} split animation file(s))"
            : string.Empty;
        return $"Finished exporting {primaryFileName}{splitSuffix}";
    }

    public string FormatAnimatorClipsFailureStatus(string? errorReportPath)
    {
        var status = "Model + AnimationClips export failed.";
        if (errorReportPath != null)
        {
            status += $" Error report: {Path.GetFileName(errorReportPath)}.";
        }
        return status;
    }

    public string FormatBatchAnimationSuccessStatus(
        string actualExportFile,
        bool splitAnimations,
        int exportedFileCount,
        int selectedClipCount)
    {
        var exportedName = Path.GetFileName(actualExportFile);
        var modeSummary = splitAnimations
            ? $" ({Math.Max(1, exportedFileCount - 1)} split clip files)"
            : $" ({selectedClipCount} embedded clip(s))";
        return $"Finished exporting {exportedName}{modeSummary}";
    }

    public string FormatBatchAnimationFailureStatus(string suggestedBaseName, string? errorMessage)
    {
        return errorMessage != null
            ? $"Error batch exporting animations: {errorMessage}"
            : $"Could not batch export animations for {suggestedBaseName}.";
    }

    public string FormatPreviewModelSuccessStatus(string actualExportFile)
        => $"Finished exporting {Path.GetFileName(actualExportFile)}";

    public string FormatPreviewModelFailureStatus(string suggestedBaseName, string? errorMessage)
    {
        return errorMessage != null
            ? $"Error exporting model: {errorMessage}"
            : $"Could not export active 3D preview ({suggestedBaseName}).";
    }

    public string FormatModelGroupSuccessStatus(string exportFile)
        => $"Finished exporting Model Group FBX: {Path.GetFileName(exportFile)}";

    public string FormatModelGroupFailureStatus(string primaryAssetName, string? errorMessage)
    {
        return errorMessage != null
            ? $"Error exporting Model Group FBX: {errorMessage}"
            : $"No Model Group found for {primaryAssetName}.";
    }

    public string FormatMergedModelSuccessStatus(string exportFile)
        => $"Finished exporting {Path.GetFileName(exportFile)}";

    public string FormatMergedModelFailureStatus(string? errorReportPath)
    {
        var status = "Merged model export failed.";
        if (errorReportPath != null)
        {
            status += $" Error report: {Path.GetFileName(errorReportPath)}.";
        }
        return status;
    }

    public string ApplyBulkExportOutcome(
        ExportViewModel exportState,
        BulkExportSummary summary,
        string savePath,
        IReadOnlyList<string>? loggedErrors,
        Action<string> statusUpdate,
        out string? errorReportPath)
    {
        errorReportPath = WriteErrorReport(savePath, summary.Errors, loggedErrors);
        var status = FormatBulkExportSummary(summary, errorReportPath);
        exportState.Complete(
            summary.Exported,
            summary.Skipped,
            summary.Failed,
            status,
            errorReportPath,
            summary.WasCancelled);
        statusUpdate(status);
        return status;
    }

    public string ApplySplitObjectsOutcome(
        ExportViewModel exportState,
        SplitObjectsExportSummary summary,
        string exportRoot,
        IReadOnlyList<string>? loggedErrors,
        Action<string> statusUpdate,
        out string? errorReportPath)
    {
        errorReportPath = WriteErrorReport(exportRoot, summary.Errors, loggedErrors);
        var status = FormatSplitObjectsSummary(summary, errorReportPath);
        exportState.Complete(
            summary.Exported,
            skipped: 0,
            failed: summary.Failed,
            statusText: status,
            errorLogPath: errorReportPath,
            wasCancelled: summary.WasCancelled);
        statusUpdate(status);
        return status;
    }
}
