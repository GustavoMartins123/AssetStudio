#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Editing;
using AssetStudio.Live2D;

namespace AssetStudio.Avalonia.Services
{
    public sealed record Live2DGuiExportSummary(
        int ModelCount,
        int MotionCount,
        int ExpressionCount,
        int PhysicsCount,
        ExportOutcomeStatus Status,
        string? ReportPath,
        string StatusMessage);

    public sealed record TextAssetEditCopyResult(
        string EditedFilePath,
        string BackupFilePath,
        string OutputDirectory,
        bool IsUnityFsBundle,
        string? SerializedEntryName,
        long PathId,
        int ReplacementByteCount);

    /// <summary>
    /// Pure (non-Avalonia) bridge service exposing core Live2D export and verified TextAsset copy-editing
    /// workflows to both MainWindow and headless MVVM tests.
    /// </summary>
    public static class GuiFeatureBridgeService
    {
        public const int MaxTextAssetEditBytes = 128 * 1024 * 1024;

        public static Live2DGuiExportSummary ExportLive2DModels(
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

            return new Live2DGuiExportSummary(
                ModelCount: result.Models.Count,
                MotionCount: motions,
                ExpressionCount: expressions,
                PhysicsCount: physics,
                Status: result.Report.Status,
                ReportPath: reportPath,
                StatusMessage: message);
        }

        public static TextAssetEditCopyResult CreateVerifiedTextAssetEditedCopy(
            string sourceFilePath,
            string? serializedEntryName,
            long pathId,
            string replacementFilePath,
            string destinationRootDirectory,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(sourceFilePath))
            {
                throw new ArgumentException("Source file path is required.", nameof(sourceFilePath));
            }
            if (string.IsNullOrWhiteSpace(replacementFilePath))
            {
                throw new ArgumentException("Replacement file path is required.", nameof(replacementFilePath));
            }
            if (string.IsNullOrWhiteSpace(destinationRootDirectory))
            {
                throw new ArgumentException("Destination directory is required.", nameof(destinationRootDirectory));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullReplacement = Path.GetFullPath(replacementFilePath);
            string fullDestinationRoot = Path.GetFullPath(destinationRootDirectory);

            if (!File.Exists(fullSource))
            {
                throw new FileNotFoundException($"Source file not found: '{fullSource}'.", fullSource);
            }
            if (!File.Exists(fullReplacement))
            {
                throw new FileNotFoundException($"Replacement file not found: '{fullReplacement}'.", fullReplacement);
            }

            Directory.CreateDirectory(fullDestinationRoot);

            byte[] replacementBytes;
            bool isBundle;
            using (var sourceStream = File.Open(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var replacementStream = File.Open(fullReplacement, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (sourceStream.Length > MaxTextAssetEditBytes || replacementStream.Length > MaxTextAssetEditBytes)
                {
                    throw new NotSupportedException("Source and replacement files must be at most 128 MiB.");
                }

                int probeLen = (int)Math.Min(256, sourceStream.Length);
                byte[] headerBytes = new byte[probeLen];
                if (probeLen > 0)
                {
                    sourceStream.ReadExactly(headerBytes);
                }
                isBundle = UnityHeaderProbe.TryParseUnityBundleHeader(
                    headerBytes,
                    0,
                    sourceStream.Length,
                    out _,
                    out _,
                    out _,
                    out _,
                    requireStrictValidation: true);

                if (isBundle && string.IsNullOrWhiteSpace(serializedEntryName))
                {
                    throw new InvalidDataException("UnityFS bundle editing requires the serialized entry name containing the TextAsset.");
                }

                replacementBytes = new byte[checked((int)replacementStream.Length)];
                replacementStream.ReadExactly(replacementBytes);
            }

            string sourceFileName = Path.GetFileName(fullSource);
            string safeBase = AssetExportHelper.FixFileName(Path.GetFileNameWithoutExtension(sourceFileName));
            if (string.IsNullOrWhiteSpace(safeBase))
            {
                safeBase = "asset";
            }

            string outputDir = AllocateUniqueSubdirectory(
                fullDestinationRoot,
                $"edited_{safeBase}_{pathId.ToString(CultureInfo.InvariantCulture)}");

            string stagingDir = Path.Combine(fullDestinationRoot, $".assetstudio-edit-{Guid.NewGuid():N}");
            string stagedEdited = Path.Combine(stagingDir, sourceFileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(stagingDir);

            bool committed = false;
            try
            {
                using (var sourceStream = File.Open(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var backupStream = new FileStream(stagedBackup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    sourceStream.CopyTo(backupStream);
                    backupStream.Flush(flushToDisk: true);
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (isBundle)
                {
                    BundleTextAssetEditor.WriteUncompressedCopy(
                        stagedBackup,
                        serializedEntryName!,
                        pathId,
                        replacementBytes,
                        stagedEdited);
                }
                else
                {
                    TextAssetEditor.WriteEditedCopy(
                        stagedBackup,
                        pathId,
                        replacementBytes,
                        stagedEdited);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingDir, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (File.Exists(stagedEdited)) File.Delete(stagedEdited); } catch { }
                    try { if (File.Exists(stagedBackup)) File.Delete(stagedBackup); } catch { }
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(outputDir, sourceFileName);
            string finalBackup = finalEdited + ".bak";
            return new TextAssetEditCopyResult(
                EditedFilePath: finalEdited,
                BackupFilePath: finalBackup,
                OutputDirectory: outputDir,
                IsUnityFsBundle: isBundle,
                SerializedEntryName: isBundle ? serializedEntryName : null,
                PathId: pathId,
                ReplacementByteCount: replacementBytes.Length);
        }

        private static string AllocateUniqueSubdirectory(string rootDir, string baseName)
        {
            string candidate = Path.Combine(rootDir, baseName);
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                return candidate;
            }

            for (int i = 1; i < 10_000; i++)
            {
                candidate = Path.Combine(rootDir, $"{baseName}_{i}");
                if (!Directory.Exists(candidate) && !File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return Path.Combine(rootDir, $"{baseName}_{Guid.NewGuid():N}");
        }
    }
}
