#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Live2D;

namespace AssetStudio.UseCases;

public sealed record Live2DExportSummary(
    int ModelCount,
    int MotionCount,
    int ExpressionCount,
    int PhysicsCount,
    ExportOutcomeStatus Status,
    string? ReportPath,
    string StatusMessage);

public static class Live2DExportUseCases
{
    public static Live2DExportSummary ExportModels(
        IReadOnlyList<SerializedFile> assetsFiles,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetsFiles);
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        string fullOutput = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullOutput);

        var result = Live2DExporter.ExportModels(assetsFiles, fullOutput, cancellationToken);
        string? reportPath = null;
        if (result.Models.Count > 0 || result.Report.Diagnostics.Count > 0)
        {
            reportPath = Path.Combine(fullOutput, "live2d_export_report.json");
            result.Report.WriteJson(reportPath);
        }

        int motions = result.Models.Sum(static m => m.MotionPaths.Count);
        int expressions = result.Models.Sum(static m => m.ExpressionPaths.Count);
        int physics = result.Models.Count(static m => !string.IsNullOrWhiteSpace(m.PhysicsPath));

        string message = result.Models.Count == 0
            ? "No Live2D Cubism (.moc3) models were found in the loaded files."
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Exported {result.Models.Count} Live2D model(s) ({motions} motion(s), {expressions} expression(s), {physics} physics file(s)) — status: {result.Report.Status}.");

        return new Live2DExportSummary(
            ModelCount: result.Models.Count,
            MotionCount: motions,
            ExpressionCount: expressions,
            PhysicsCount: physics,
            Status: result.Report.Status,
            ReportPath: reportPath,
            StatusMessage: message);
    }
}
