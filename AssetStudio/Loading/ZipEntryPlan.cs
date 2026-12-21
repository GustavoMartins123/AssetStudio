using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;

namespace AssetStudio;

internal sealed class ZipEntryPlan
{
    internal Dictionary<string, List<(int Index, ZipArchiveEntry Entry)>> SplitFiles { get; } = new(StringComparer.Ordinal);
    internal List<(ZipArchiveEntry Entry, string NormalizedPath, string EntryName)> Entries { get; } = [];

    internal ZipEntryPlan(ZipArchive archive, FileReader reader, AssetContainerLoader traversal)
    {
        var context = traversal.Context;
        // Android packages (.apk/.aab/.obb) keep Unity files under "assets/" or "base/assets/".
        bool androidUnityPackage = IsAndroidUnityPackage(archive);
        bool ShouldLoadEntry(string normalizedEntryPath) =>
            !string.IsNullOrEmpty(normalizedEntryPath)
            && (!androidUnityPackage || IsInAndroidAssetsFolder(normalizedEntryPath));

        // Validate all entry paths against Zip-Slip before registering or opening any payload.
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            traversal.ThrowIfCanceled();
            if (string.IsNullOrEmpty(entry.Name) || ArchiveContainerReader.IsDirectoryEntryName(entry.FullName))
            {
                continue;
            }

            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
            {
                context.ReportLoadError(
                    $"Rejected symbolic link archive entry '{entry.FullName}' in {reader.FileName}",
                    new InvalidDataException($"Blocked symbolic link archive entry '{entry.FullName}'."),
                    filePath: reader.FullPath,
                    defaultStage: AssetOperationStage.Read);
                continue;
            }

            if (!ArchiveContainerReader.TrySanitizeEntryPath(entry.FullName, out string normalizedEntryPath, out string? pathError))
            {
                context.ReportLoadError(
                    $"Rejected unsafe archive entry '{entry.FullName}' in {reader.FileName}",
                    new InvalidDataException($"Blocked unsafe archive entry path '{entry.FullName}': {pathError}"),
                    filePath: reader.FullPath,
                    defaultStage: AssetOperationStage.Read);
                continue;
            }

            if (!ShouldLoadEntry(normalizedEntryPath))
            {
                continue;
            }

            string entryFileName = ArchiveContainerReader.GetVirtualFileName(normalizedEntryPath);
            if (TryParseZipSplitPart(entryFileName, out int suffixStart, out int partIndex))
            {
                string basePath = normalizedEntryPath[..^(entryFileName.Length - suffixStart)];
                if (!SplitFiles.TryGetValue(basePath, out var parts))
                {
                    parts = new List<(int Index, ZipArchiveEntry Entry)>();
                    SplitFiles.Add(basePath, parts);
                    context.ImportFilesHash.TryAdd(entryFileName[..suffixStart], 0);
                }
                parts.Add((partIndex, entry));
            }
            else
            {
                context.ImportFilesHash.TryAdd(entryFileName, 0);
                Entries.Add((entry, normalizedEntryPath, entryFileName));
            }
        }
    }

    internal static bool TryParseZipSplitPart(string entryName, out int suffixStart, out int partIndex)
    {
        const string splitSuffix = ".split";
        suffixStart = entryName.LastIndexOf(splitSuffix, StringComparison.Ordinal);
        partIndex = 0;
        if (suffixStart <= 0)
        {
            return false;
        }

        var suffix = entryName.AsSpan(suffixStart + splitSuffix.Length);
        return !suffix.IsEmpty && (suffix.Length == 1 || suffix[0] != '0')
            && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out partIndex);
    }

    private static bool IsAndroidUnityPackage(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (name.StartsWith("assets/bin/Data/", StringComparison.Ordinal)
                || name.Contains("/assets/bin/Data/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInAndroidAssetsFolder(string entryFullName)
    {
        return entryFullName.StartsWith("assets/", StringComparison.Ordinal)
            || entryFullName.Contains("/assets/", StringComparison.Ordinal);
    }
}
