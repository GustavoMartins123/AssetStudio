using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Indexing;

namespace AssetStudio.Avalonia.Services;

internal static class UnreadableFilesHistory
{
    private static StringComparer PathComparer => EncryptionBarrierSamples.PlatformPathComparer;

    public static List<AssetDiagnostic> StillUnreadable(
        IReadOnlyList<UnreadableFileRecord> saved,
        ProjectScanResult scan,
        IReadOnlyCollection<string>? filesReadAgain)
    {
        var result = new List<AssetDiagnostic>();
        if (saved == null || saved.Count == 0 || scan == null)
        {
            return result;
        }

        var scanned = IndexScan(scan);
        var readAgain = filesReadAgain == null
            ? null
            : new HashSet<string>(filesReadAgain, PathComparer);
        foreach (var record in saved)
        {
            if (record == null
                || string.IsNullOrWhiteSpace(record.Path)
                || string.IsNullOrWhiteSpace(record.SourcePath)
                || !scanned.TryGetValue(record.SourcePath, out var source)
                || source.Size != record.SourceSize
                || source.LastWriteTimeUtcTicks != record.SourceLastWriteUtcTicks
                || (readAgain != null && readAgain.Contains(record.SourcePath)))
            {
                continue;
            }

            result.Add(new AssetDiagnostic(
                record.Code,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Error,
                record.Message,
                FilePath: record.Path));
        }

        return result;
    }

    public static List<UnreadableFileRecord> ToRecords(IReadOnlyList<AssetDiagnostic> failures, ProjectScanResult scan)
    {
        var result = new List<UnreadableFileRecord>();
        if (failures == null || failures.Count == 0 || scan == null)
        {
            return result;
        }

        var scanned = IndexScan(scan);
        foreach (var failure in failures)
        {
            if (string.IsNullOrWhiteSpace(failure.FilePath))
            {
                continue;
            }

            var source = FindScannedFile(failure.FilePath, scanned);
            if (source == null)
            {
                continue;
            }

            result.Add(new UnreadableFileRecord(
                failure.FilePath,
                failure.Code,
                failure.Message,
                source.Path,
                source.Size,
                source.LastWriteTimeUtcTicks));
        }

        return result;
    }

    private static Dictionary<string, ScannedFileInfo> IndexScan(ProjectScanResult scan)
    {
        var scanned = new Dictionary<string, ScannedFileInfo>(scan.Files.Count, PathComparer);
        foreach (var file in scan.Files)
        {
            if (!string.IsNullOrWhiteSpace(file.Path))
            {
                scanned[file.Path] = file;
            }
        }

        return scanned;
    }

    private static ScannedFileInfo? FindScannedFile(string path, Dictionary<string, ScannedFileInfo> scanned)
    {
        string? candidate = path;
        while (!string.IsNullOrEmpty(candidate))
        {
            if (scanned.TryGetValue(candidate, out var file))
            {
                return file;
            }

            candidate = Path.GetDirectoryName(candidate);
        }

        return null;
    }
}
