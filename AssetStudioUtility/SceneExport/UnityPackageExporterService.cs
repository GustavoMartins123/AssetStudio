using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace AssetStudio;

public sealed class UnityPackageExportOptions
{
    public required string SourceProjectOrAssetsDirectory { get; init; }
    public required string OutputPackagePath { get; init; }
    public bool IncludeScripts { get; init; } = true;
    public bool OverwriteExisting { get; init; } = true;
    public CompressionLevel CompressionLevel { get; init; } = CompressionLevel.Optimal;
    public bool ThrowOnCancellation { get; init; } = false;
}

public sealed class UnityPackageExportResult
{
    public bool Success { get; init; }
    public ExportOutcomeStatus Status { get; init; } = ExportOutcomeStatus.Completed;
    public bool IsPartial { get; init; }
    public string OutputPackagePath { get; init; } = string.Empty;
    public int TotalEntriesPacked { get; init; }
    public int AssetEntriesPacked { get; init; }
    public int FolderEntriesPacked { get; init; }
    public int SkippedEntriesCount { get; init; }
    public int FailedEntriesCount { get; init; }
    public long TotalBytesWritten { get; init; }
    public long ElapsedMs { get; init; }
    public List<string> Warnings { get; init; } = new();
    public List<ExportDiagnostic> Diagnostics { get; init; } = new();
    public ExportReport? Report { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class UnityPackageInspectionResult
{
    public bool IsValid { get; init; }
    public int AssetCount { get; init; }
    public int FolderCount { get; init; }
    public int DuplicateGuidCount { get; init; }
    public int InvalidEntryCount { get; init; }
    public List<string> Pathnames { get; init; } = new();
    public List<string> Guids { get; init; } = new();
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Packs a Unity project's Assets/ tree into a standard Unity .unitypackage (Tar + GZip) archive
/// and inspects existing .unitypackage archives for structural validity.
/// </summary>
public sealed class UnityPackageExporterService
{
    private const int StreamBufferSize = 65_536;
    private const int TarBlockSize = 512;
    private const long MaxUstarFileSize = (1L << 33) - 1;
    private const int ExpectedGuidLength = 32;
    private const UnixFileMode StandardEntryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private static readonly byte[] TarZeroBlocks = new byte[TarBlockSize * 2];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs",
        ".asmdef",
        ".asmref"
    };

    private static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExportManifest.json"
    };

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProjectSettings",
        "Library",
        "Temp",
        "Logs",
        "Obj",
        "UserSettings",
        ".git"
    };

    private sealed class PackagePackItem
    {
        public required string Guid { get; init; }
        public required string UnityPathname { get; init; }
        public required string MetaFullPath { get; init; }
        public string? AssetFullPath { get; init; }
        public bool IsFolder => AssetFullPath == null;
    }

    private sealed class InspectionGuidState
    {
        public bool HasPathname { get; set; }
        public bool HasMeta { get; set; }
        public bool HasAsset { get; set; }
        public string? Pathname { get; set; }
    }

    public UnityPackageExportResult ExportFromUnityProjectDirectory(
        UnityPackageExportOptions options,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();
        var diagnostics = new List<ExportDiagnostic>();

        if (string.IsNullOrWhiteSpace(options.SourceProjectOrAssetsDirectory))
        {
            return BuildFailure(options, options.OutputPackagePath, "Source project or Assets directory must not be empty.", sw.ElapsedMilliseconds, warnings, diagnostics, code: "PackageInvalidOptions");
        }

        if (string.IsNullOrWhiteSpace(options.OutputPackagePath))
        {
            return BuildFailure(options, string.Empty, "Output .unitypackage path must not be empty.", sw.ElapsedMilliseconds, warnings, diagnostics, code: "PackageInvalidOptions");
        }

        string sourceFullDir;
        string outputFullPath;
        try
        {
            sourceFullDir = Path.GetFullPath(options.SourceProjectOrAssetsDirectory);
            outputFullPath = Path.GetFullPath(options.OutputPackagePath);
        }
        catch (Exception ex)
        {
            return BuildFailure(options, options.OutputPackagePath, $"Invalid path: {ex.Message}", sw.ElapsedMilliseconds, warnings, diagnostics, code: "PackageInvalidPath");
        }

        if (!Directory.Exists(sourceFullDir))
        {
            return BuildFailure(options, outputFullPath, $"Source directory does not exist: '{sourceFullDir}'.", sw.ElapsedMilliseconds, warnings, diagnostics, code: "PackageMissingSourceDirectory");
        }

        if (IsReparsePointOrSymlink(sourceFullDir))
        {
            return BuildFailure(options, outputFullPath, $"Refusing to pack symlinked source directory: '{sourceFullDir}'.", sw.ElapsedMilliseconds, warnings, diagnostics, code: "PackageUnsafeSourceDirectory");
        }

        if (!options.OverwriteExisting && File.Exists(outputFullPath))
        {
            return BuildFailure(options, outputFullPath, $"Output package already exists and OverwriteExisting is false: '{outputFullPath}'.", sw.ElapsedMilliseconds, warnings, diagnostics, code: "PackageOutputAlreadyExists");
        }

        if (!TryLocateAssetsRoot(sourceFullDir, out var assetsRootDir, out var locateError))
        {
            return BuildFailure(options, outputFullPath, locateError, sw.ElapsedMilliseconds, warnings, diagnostics, code: "PackageMissingAssetsRoot");
        }

        var assetsRootWithSep = EnsureTrailingSeparator(assetsRootDir);
        var packItems = new List<PackagePackItem>();
        var seenGuids = new Dictionary<string, string>(StringComparer.Ordinal);
        int skippedCount = 0;
        int failedCount = 0;

        progress?.Report((5, "Scanning Assets/ tree and validating .meta GUIDs..."));

        try
        {
            ct.ThrowIfCancellationRequested();

            CollectPackItems(
                assetsRootDir,
                assetsRootWithSep,
                outputFullPath,
                options.IncludeScripts,
                packItems,
                seenGuids,
                warnings,
                diagnostics,
                ref skippedCount,
                ref failedCount,
                ct);

            if (packItems.Count == 0)
            {
                return BuildFailure(
                    options,
                    outputFullPath,
                    "No valid Unity assets or folders with valid .meta files were found to pack.",
                    sw.ElapsedMilliseconds,
                    warnings,
                    diagnostics,
                    skippedCount,
                    failedCount,
                    code: "PackageNoValidEntries");
            }

            // Deterministic ordering: folders and files sorted by Unity pathname (Ordinal).
            packItems.Sort(static (a, b) =>
            {
                int cmp = string.Compare(a.UnityPathname, b.UnityPathname, StringComparison.Ordinal);
                return cmp != 0 ? cmp : string.Compare(a.Guid, b.Guid, StringComparison.Ordinal);
            });

            var outputDir = Path.GetDirectoryName(outputFullPath);
            if (!string.IsNullOrEmpty(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            var tempOutputPath = Path.Combine(
                string.IsNullOrEmpty(outputDir) ? Directory.GetCurrentDirectory() : outputDir,
                $".{Path.GetFileName(outputFullPath)}.{Guid.NewGuid():N}.tmp");

            int assetEntriesPacked = 0;
            int folderEntriesPacked = 0;
            int packFailedCount = 0;
            long totalBytesWritten = 0;

            try
            {
                WriteTarGzArchive(
                    tempOutputPath,
                    packItems,
                    options.CompressionLevel,
                    progress,
                    warnings,
                    diagnostics,
                    out assetEntriesPacked,
                    out folderEntriesPacked,
                    out packFailedCount,
                    ct);

                failedCount += packFailedCount;
                int totalPacked = assetEntriesPacked + folderEntriesPacked;
                if (totalPacked == 0)
                {
                    TryDeleteFileQuietly(tempOutputPath);
                    sw.Stop();
                    return BuildFailure(
                        options,
                        outputFullPath,
                        "All candidate Unity package entries failed to read while building the archive.",
                        sw.ElapsedMilliseconds,
                        warnings,
                        diagnostics,
                        skippedCount,
                        failedCount,
                        code: "PackageAllEntriesFailed");
                }

                var fileInfo = new FileInfo(tempOutputPath);
                totalBytesWritten = fileInfo.Exists ? fileInfo.Length : 0;

                File.Move(tempOutputPath, outputFullPath, overwrite: options.OverwriteExisting);
            }
            catch
            {
                TryDeleteFileQuietly(tempOutputPath);
                throw;
            }

            sw.Stop();
            int entriesPacked = assetEntriesPacked + folderEntriesPacked;
            var status = ExportReport.ComputeOutcomeStatus(
                exportedCount: entriesPacked,
                skippedCount: skippedCount,
                partialCount: 0,
                failedCount: failedCount);
            var isPartial = status == ExportOutcomeStatus.Partial;
            var statusSuffix = isPartial ? $" ({failedCount:N0} entry(ies) failed)" : string.Empty;
            progress?.Report((100, $"Packed {entriesPacked:N0} entry(ies) into {Path.GetFileName(outputFullPath)}{statusSuffix}."));

            var report = BuildExportReport(
                options,
                outputFullPath,
                status,
                sw.ElapsedMilliseconds,
                exportedCount: entriesPacked,
                skippedCount: skippedCount,
                failedCount: failedCount,
                cancelledCount: 0,
                diagnostics);

            return new UnityPackageExportResult
            {
                Success = true,
                Status = status,
                IsPartial = isPartial,
                OutputPackagePath = outputFullPath,
                TotalEntriesPacked = entriesPacked,
                AssetEntriesPacked = assetEntriesPacked,
                FolderEntriesPacked = folderEntriesPacked,
                SkippedEntriesCount = skippedCount,
                FailedEntriesCount = failedCount,
                TotalBytesWritten = totalBytesWritten,
                ElapsedMs = sw.ElapsedMilliseconds,
                Warnings = warnings,
                Diagnostics = diagnostics,
                Report = report
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            if (options.ThrowOnCancellation)
            {
                throw;
            }

            return BuildCancelled(options, outputFullPath, sw.ElapsedMilliseconds, warnings, diagnostics, skippedCount, failedCount);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BuildFailure(options, outputFullPath, ex.Message, sw.ElapsedMilliseconds, warnings, diagnostics, skippedCount, failedCount, code: "PackageExportError");
        }
    }

    public static UnityPackageInspectionResult InspectUnityPackage(string packagePath)
    {
        if (string.IsNullOrWhiteSpace(packagePath))
        {
            return new UnityPackageInspectionResult
            {
                IsValid = false,
                ErrorMessage = "Package path must not be empty."
            };
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(packagePath);
        }
        catch (Exception ex)
        {
            return new UnityPackageInspectionResult
            {
                IsValid = false,
                ErrorMessage = $"Invalid package path: {ex.Message}"
            };
        }

        if (!File.Exists(fullPath))
        {
            return new UnityPackageInspectionResult
            {
                IsValid = false,
                ErrorMessage = $"Package file does not exist: '{fullPath}'."
            };
        }

        var guidStates = new Dictionary<string, InspectionGuidState>(StringComparer.Ordinal);
        var seenSubEntries = new HashSet<(string Guid, string SubName)>();
        var orderedGuids = new List<string>();
        int duplicateCount = 0;
        int invalidCount = 0;

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize);
            using var gzip = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: false);
            using var tarReader = new TarReader(gzip, leaveOpen: false);

            while (tarReader.GetNextEntry(copyData: false) is { } entry)
            {
                var rawName = (entry.Name ?? string.Empty).Replace('\\', '/').Trim();
                while (rawName.StartsWith("./", StringComparison.Ordinal))
                {
                    rawName = rawName[2..];
                }
                rawName = rawName.TrimStart('/');

                if (string.IsNullOrEmpty(rawName) || rawName == ".")
                {
                    continue;
                }

                if (entry.EntryType == TarEntryType.Directory)
                {
                    var dirToken = rawName.TrimEnd('/');
                    if (dirToken.Length > 0 && !IsValidUnityGuid(dirToken))
                    {
                        invalidCount++;
                    }
                    continue;
                }

                var slashIdx = rawName.IndexOf('/');
                if (slashIdx <= 0 || slashIdx != rawName.LastIndexOf('/'))
                {
                    invalidCount++;
                    continue;
                }

                var guidToken = rawName[..slashIdx];
                var subFile = rawName[(slashIdx + 1)..];
                if (!IsValidUnityGuid(guidToken))
                {
                    invalidCount++;
                    continue;
                }

                var normalizedGuid = guidToken.ToLowerInvariant();
                if (!seenSubEntries.Add((normalizedGuid, subFile)))
                {
                    duplicateCount++;
                    continue;
                }

                if (!guidStates.TryGetValue(normalizedGuid, out var state))
                {
                    state = new InspectionGuidState();
                    guidStates[normalizedGuid] = state;
                    orderedGuids.Add(normalizedGuid);
                }

                switch (subFile)
                {
                    case "pathname":
                        state.HasPathname = true;
                        var pathname = ReadEntryUtf8Text(entry.DataStream);
                        if (string.IsNullOrWhiteSpace(pathname) || ContainsPathTraversal(pathname))
                        {
                            invalidCount++;
                        }
                        else
                        {
                            state.Pathname = pathname;
                        }
                        break;

                    case "asset.meta":
                        state.HasMeta = true;
                        var metaText = ReadEntryUtf8Text(entry.DataStream);
                        if (!TryExtractGuidFromMetaContent(metaText, out var metaGuid)
                            || !string.Equals(metaGuid, normalizedGuid, StringComparison.Ordinal))
                        {
                            invalidCount++;
                        }
                        break;

                    case "asset":
                        state.HasAsset = true;
                        break;

                    case "preview.png":
                        // Optional Unity Asset Store thumbnail entry.
                        break;

                    default:
                        invalidCount++;
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            return new UnityPackageInspectionResult
            {
                IsValid = false,
                DuplicateGuidCount = duplicateCount,
                InvalidEntryCount = invalidCount,
                ErrorMessage = $"Failed to read .unitypackage archive: {ex.Message}"
            };
        }

        int assetCount = 0;
        int folderCount = 0;
        var pathnames = new List<string>(orderedGuids.Count);
        var validGuids = new List<string>(orderedGuids.Count);

        for (int i = 0; i < orderedGuids.Count; i++)
        {
            var g = orderedGuids[i];
            var st = guidStates[g];
            if (!st.HasPathname || !st.HasMeta || string.IsNullOrWhiteSpace(st.Pathname))
            {
                invalidCount++;
                continue;
            }

            validGuids.Add(g);
            pathnames.Add(st.Pathname);

            if (st.HasAsset)
            {
                assetCount++;
            }
            else
            {
                folderCount++;
            }
        }

        bool isValid = invalidCount == 0 && duplicateCount == 0 && (assetCount + folderCount) > 0;
        string? errorMsg = null;
        if (!isValid)
        {
            errorMsg = (assetCount + folderCount) == 0
                ? "Archive contains no valid Unity package entries."
                : string.Create(CultureInfo.InvariantCulture, $"Archive validation failed: {invalidCount} invalid entry(ies), {duplicateCount} duplicate GUID entry(ies).");
        }

        return new UnityPackageInspectionResult
        {
            IsValid = isValid,
            AssetCount = assetCount,
            FolderCount = folderCount,
            DuplicateGuidCount = duplicateCount,
            InvalidEntryCount = invalidCount,
            Pathnames = pathnames,
            Guids = validGuids,
            ErrorMessage = errorMsg
        };
    }

    public static bool TryExtractGuidFromMetaFile(string metaFilePath, out string guid)
    {
        guid = string.Empty;
        if (string.IsNullOrWhiteSpace(metaFilePath) || !File.Exists(metaFilePath))
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(metaFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);

            string? line;
            int lineCount = 0;
            while ((line = sr.ReadLine()) != null && lineCount < 64)
            {
                lineCount++;
                if (TryParseGuidLine(line, out guid))
                {
                    return true;
                }
            }
        }
        catch
        {
            guid = string.Empty;
        }

        return false;
    }

    public static bool TryExtractGuidFromMetaContent(string? content, out string guid)
    {
        guid = string.Empty;
        if (string.IsNullOrEmpty(content))
        {
            return false;
        }

        using var sr = new StringReader(content);
        string? line;
        int lineCount = 0;
        while ((line = sr.ReadLine()) != null && lineCount < 64)
        {
            lineCount++;
            if (TryParseGuidLine(line, out guid))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsValidUnityGuid(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length != ExpectedGuidLength)
        {
            return false;
        }

        for (int i = 0; i < ExpectedGuidLength; i++)
        {
            char c = candidate[i];
            bool isHex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseGuidLine(string line, out string guid)
    {
        guid = string.Empty;
        var span = line.AsSpan().Trim();
        if (!span.StartsWith("guid:", StringComparison.Ordinal))
        {
            return false;
        }

        var value = span[5..].Trim();
        if (value.Length != ExpectedGuidLength)
        {
            return false;
        }

        for (int i = 0; i < ExpectedGuidLength; i++)
        {
            char c = value[i];
            bool isHex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        guid = value.ToString().ToLowerInvariant();
        return true;
    }

    private static bool TryLocateAssetsRoot(string sourceFullDir, out string assetsRootDir, out string errorMessage)
    {
        assetsRootDir = string.Empty;
        errorMessage = string.Empty;

        var directAssetsDir = Path.Combine(sourceFullDir, "Assets");
        if (Directory.Exists(directAssetsDir))
        {
            if (IsReparsePointOrSymlink(directAssetsDir))
            {
                errorMessage = $"Refusing to follow symlinked Assets directory: '{directAssetsDir}'.";
                return false;
            }

            assetsRootDir = Path.GetFullPath(directAssetsDir);
            return true;
        }

        var leafName = Path.GetFileName(sourceFullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.Equals(leafName, "Assets", StringComparison.OrdinalIgnoreCase))
        {
            assetsRootDir = sourceFullDir;
            return true;
        }

        // Accept sourceFullDir directly if it already contains Unity .meta files without a parent Assets/ wrapper.
        try
        {
            foreach (var _ in Directory.EnumerateFiles(sourceFullDir, "*.meta", SearchOption.TopDirectoryOnly))
            {
                assetsRootDir = sourceFullDir;
                return true;
            }
        }
        catch (Exception ex)
        {
            errorMessage = $"Unable to inspect source directory '{sourceFullDir}': {ex.Message}";
            return false;
        }

        errorMessage = $"No Assets/ directory or .meta files were found in '{sourceFullDir}'.";
        return false;
    }

    private static void CollectPackItems(
        string assetsRootDir,
        string assetsRootWithSep,
        string outputFullPath,
        bool includeScripts,
        List<PackagePackItem> packItems,
        Dictionary<string, string> seenGuids,
        List<string> warnings,
        List<ExportDiagnostic> diagnostics,
        ref int skippedCount,
        ref int failedCount,
        CancellationToken ct)
    {
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var dirStack = new Stack<string>();
        dirStack.Push(assetsRootDir);

        static void RecordSkipped(
            List<string> warnList,
            List<ExportDiagnostic> diagList,
            string code,
            string assetType,
            string assetName,
            string sourceFile,
            string fieldOrResource,
            string message)
        {
            warnList.Add(message);
            diagList.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Skipped,
                Code = code,
                AssetType = assetType,
                AssetName = assetName,
                SourceFile = sourceFile,
                FieldOrResource = fieldOrResource,
                Message = message
            });
        }

        while (dirStack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var currentDir = dirStack.Pop();

            string[] subDirs;
            string[] files;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
                files = Directory.GetFiles(currentDir);
            }
            catch (Exception ex)
            {
                var msg = $"Unable to enumerate '{currentDir}': {ex.Message}";
                warnings.Add(msg);
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Error,
                    Outcome = ExportItemOutcome.Failed,
                    Code = "PackageDirectoryEnumerationError",
                    AssetType = "Folder",
                    AssetName = Path.GetFileName(currentDir) ?? currentDir,
                    SourceFile = currentDir,
                    FieldOrResource = currentDir,
                    Message = msg
                });
                failedCount++;
                continue;
            }

            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            // Process subdirectories (push in reverse so iterative DFS visits in deterministic alphabetical order).
            var dirsToVisit = new List<string>(subDirs.Length);
            for (int i = 0; i < subDirs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var subDir = Path.GetFullPath(subDirs[i]);
                var dirName = Path.GetFileName(subDir);

                if (ExcludedDirectoryNames.Contains(dirName))
                {
                    continue;
                }

                if (!IsPathStrictlyConfined(assetsRootWithSep, subDir) || IsReparsePointOrSymlink(subDir))
                {
                    RecordSkipped(warnings, diagnostics, "PackageUnsafePath", "Folder", dirName, subDir, dirName,
                        $"Skipped symlink or out-of-root directory: '{dirName}'.");
                    skippedCount++;
                    continue;
                }

                var relPosix = BuildUnityAssetPathname(assetsRootDir, subDir);
                if (relPosix == null)
                {
                    RecordSkipped(warnings, diagnostics, "PackageInvalidRelativePath", "Folder", dirName, subDir, dirName,
                        $"Skipped directory with invalid relative path: '{dirName}'.");
                    skippedCount++;
                    continue;
                }

                if (!includeScripts && IsUnderScriptsSubtree(relPosix))
                {
                    continue;
                }

                var metaPath = subDir + ".meta";
                if (!IsPathStrictlyConfined(assetsRootWithSep, metaPath) || IsReparsePointOrSymlink(metaPath))
                {
                    RecordSkipped(warnings, diagnostics, "PackageUnsafeMetaPath", "Folder", dirName, metaPath, relPosix,
                        $"Skipped folder with unsafe .meta path: '{relPosix}'.");
                    skippedCount++;
                }
                else if (!File.Exists(metaPath))
                {
                    RecordSkipped(warnings, diagnostics, "PackageMissingMeta", "Folder", dirName, subDir, relPosix,
                        $"Skipped folder without .meta file: '{relPosix}'.");
                    skippedCount++;
                }
                else if (!TryExtractGuidFromMetaFile(metaPath, out var folderGuid))
                {
                    RecordSkipped(warnings, diagnostics, "PackageInvalidMetaGuid", "Folder", dirName, metaPath, relPosix,
                        $"Skipped folder with invalid GUID in .meta file: '{relPosix}'.");
                    skippedCount++;
                }
                else if (!seenGuids.TryAdd(folderGuid, relPosix))
                {
                    RecordSkipped(warnings, diagnostics, "PackageDuplicateGuid", "Folder", dirName, metaPath, relPosix,
                        $"Skipped duplicate GUID '{folderGuid}' for folder '{relPosix}' (already bound to '{seenGuids[folderGuid]}').");
                    skippedCount++;
                }
                else
                {
                    packItems.Add(new PackagePackItem
                    {
                        Guid = folderGuid,
                        UnityPathname = relPosix,
                        MetaFullPath = metaPath,
                        AssetFullPath = null
                    });
                }

                // Still traverse into the directory so any valid assets inside aren't lost even if an outer folder lacked a .meta.
                dirsToVisit.Add(subDir);
            }

            for (int i = dirsToVisit.Count - 1; i >= 0; i--)
            {
                dirStack.Push(dirsToVisit[i]);
            }

            // Process files in currentDir.
            for (int i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var filePath = Path.GetFullPath(files[i]);
                var fileName = Path.GetFileName(filePath);

                // Ignore .meta companion files, ExportManifest.json, and the output package itself if placed inside.
                if (fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                    || ExcludedFileNames.Contains(fileName)
                    || string.Equals(filePath, outputFullPath, pathComparison))
                {
                    continue;
                }

                if (!IsPathStrictlyConfined(assetsRootWithSep, filePath) || IsReparsePointOrSymlink(filePath))
                {
                    RecordSkipped(warnings, diagnostics, "PackageUnsafePath", "Asset", fileName, filePath, fileName,
                        $"Skipped symlink or out-of-root file: '{fileName}'.");
                    skippedCount++;
                    continue;
                }

                var relPosix = BuildUnityAssetPathname(assetsRootDir, filePath);
                if (relPosix == null)
                {
                    RecordSkipped(warnings, diagnostics, "PackageInvalidRelativePath", "Asset", fileName, filePath, fileName,
                        $"Skipped file with invalid relative path: '{fileName}'.");
                    skippedCount++;
                    continue;
                }

                if (!includeScripts && (IsUnderScriptsSubtree(relPosix) || ScriptExtensions.Contains(Path.GetExtension(fileName))))
                {
                    continue;
                }

                var metaPath = filePath + ".meta";
                if (!IsPathStrictlyConfined(assetsRootWithSep, metaPath) || IsReparsePointOrSymlink(metaPath))
                {
                    RecordSkipped(warnings, diagnostics, "PackageUnsafeMetaPath", "Asset", fileName, metaPath, relPosix,
                        $"Skipped file with unsafe .meta path: '{relPosix}'.");
                    skippedCount++;
                    continue;
                }

                if (!File.Exists(metaPath))
                {
                    RecordSkipped(warnings, diagnostics, "PackageMissingMeta", "Asset", fileName, filePath, relPosix,
                        $"Skipped file without .meta: '{relPosix}'.");
                    skippedCount++;
                    continue;
                }

                if (!TryExtractGuidFromMetaFile(metaPath, out var assetGuid))
                {
                    RecordSkipped(warnings, diagnostics, "PackageInvalidMetaGuid", "Asset", fileName, metaPath, relPosix,
                        $"Skipped file with invalid GUID in .meta: '{relPosix}'.");
                    skippedCount++;
                    continue;
                }

                if (!seenGuids.TryAdd(assetGuid, relPosix))
                {
                    RecordSkipped(warnings, diagnostics, "PackageDuplicateGuid", "Asset", fileName, metaPath, relPosix,
                        $"Skipped duplicate GUID '{assetGuid}' for asset '{relPosix}' (already bound to '{seenGuids[assetGuid]}').");
                    skippedCount++;
                    continue;
                }

                packItems.Add(new PackagePackItem
                {
                    Guid = assetGuid,
                    UnityPathname = relPosix,
                    MetaFullPath = metaPath,
                    AssetFullPath = filePath
                });
            }
        }
    }

    private static void WriteTarGzArchive(
        string tempOutputPath,
        List<PackagePackItem> items,
        CompressionLevel compressionLevel,
        IProgress<(int Percent, string Status)>? progress,
        List<string> warnings,
        List<ExportDiagnostic> diagnostics,
        out int assetEntriesPacked,
        out int folderEntriesPacked,
        out int failedEntriesCount,
        CancellationToken ct)
    {
        assetEntriesPacked = 0;
        folderEntriesPacked = 0;
        failedEntriesCount = 0;

        // Stream POSIX.1-1988 USTAR headers + file payloads directly into GZipStream using a single
        // rented 64 KB ArrayPool<byte> copy buffer and unbuffered sequential FileStreams (zero
        // File.ReadAllBytes / MemoryStream / per-file buffer LOH spikes even on multi-hundred-MB assets).
        // Automatically emits a POSIX.1-2001 PAX 'x' size header only if a single asset exceeds 8 GiB.
        using var outStream = new FileStream(tempOutputPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
        using var gzipStream = new GZipStream(outStream, compressionLevel, leaveOpen: false);

        int total = items.Count;
        long modTimeUnixSeconds = Math.Clamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 0L, MaxUstarFileSize);
        byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);

        try
        {
            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = items[i];

                if ((i & 31) == 0 || i == total - 1)
                {
                    int pct = 10 + (int)((i + 1) * 88L / Math.Max(1, total));
                    progress?.Report((Math.Clamp(pct, 10, 98), $"Packing {item.UnityPathname}..."));
                }

                // Pre-open source streams BEFORE writing any TAR header so an unreadable/locked file
                // never corrupts the TAR stream or aborts the rest of the package.
                FileStream? assetStream = null;
                FileStream? metaStream = null;
                string failingPath = item.AssetFullPath ?? item.MetaFullPath;
                try
                {
                    if (!item.IsFolder)
                    {
                        failingPath = item.AssetFullPath!;
                        assetStream = OpenSequentialReadStream(item.AssetFullPath!);
                    }

                    failingPath = item.MetaFullPath;
                    metaStream = OpenSequentialReadStream(item.MetaFullPath);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    assetStream?.Dispose();
                    metaStream?.Dispose();
                    failedEntriesCount++;
                    var msg = $"Failed to open '{item.UnityPathname}' for packaging: {ex.Message}";
                    warnings.Add(msg);
                    diagnostics.Add(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "PackageAssetReadError",
                        AssetType = item.IsFolder ? "Folder" : "Asset",
                        AssetName = Path.GetFileName(item.UnityPathname),
                        SourceFile = failingPath,
                        FieldOrResource = item.UnityPathname,
                        Message = msg
                    });
                    continue;
                }

                using (assetStream)
                using (metaStream)
                {
                    // 1. <guid>/pathname (UTF-8 no BOM, forward slashes, starting with Assets/, no trailing slash)
                    WriteTarPathnameEntry(gzipStream, item.Guid, item.UnityPathname, modTimeUnixSeconds, copyBuffer);

                    // 2. <guid>/asset (files ONLY — folders MUST NOT have an asset entry per Unity spec!)
                    if (!item.IsFolder && assetStream != null)
                    {
                        WriteTarStreamEntry(gzipStream, item.Guid, "/asset", assetStream, item.AssetFullPath!, modTimeUnixSeconds, copyBuffer, ct);
                        assetEntriesPacked++;
                    }
                    else
                    {
                        folderEntriesPacked++;
                    }

                    // 3. <guid>/asset.meta (exact .meta bytes streamed directly from disk)
                    WriteTarStreamEntry(gzipStream, item.Guid, "/asset.meta", metaStream, item.MetaFullPath, modTimeUnixSeconds, copyBuffer, ct);
                }
            }

            // Standard TAR end-of-archive marker: two consecutive 512-byte zero blocks.
            gzipStream.Write(TarZeroBlocks, 0, TarBlockSize * 2);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
        }
    }

    private static FileStream OpenSequentialReadStream(string sourceFilePath)
    {
        return new FileStream(
            sourceFilePath,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = 0,
                Options = FileOptions.SequentialScan
            });
    }

    private static void WriteTarPathnameEntry(
        Stream tarOutput,
        string guid,
        string unityPathname,
        long modTimeUnixSeconds,
        byte[] scratchBuffer)
    {
        int byteCount = Utf8NoBom.GetByteCount(unityPathname);
        if (byteCount <= scratchBuffer.Length)
        {
            int written = Utf8NoBom.GetBytes(unityPathname, scratchBuffer);
            WriteTarEntryHeaderWithOptionalPax(tarOutput, guid, "/pathname", written, modTimeUnixSeconds);
            tarOutput.Write(scratchBuffer, 0, written);
            WriteTarPadding(tarOutput, written);
            return;
        }

        byte[] largeBuffer = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            int written = Utf8NoBom.GetBytes(unityPathname, largeBuffer);
            WriteTarEntryHeaderWithOptionalPax(tarOutput, guid, "/pathname", written, modTimeUnixSeconds);
            tarOutput.Write(largeBuffer, 0, written);
            WriteTarPadding(tarOutput, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(largeBuffer);
        }
    }

    private static void WriteTarStreamEntry(
        Stream tarOutput,
        string guid,
        ReadOnlySpan<char> entrySuffix,
        FileStream fs,
        string sourceFilePath,
        long modTimeUnixSeconds,
        byte[] copyBuffer,
        CancellationToken ct)
    {
        long fileLength = fs.Length;
        WriteTarEntryHeaderWithOptionalPax(tarOutput, guid, entrySuffix, fileLength, modTimeUnixSeconds);

        long remaining = fileLength;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(copyBuffer.Length, remaining);
            int bytesRead = fs.Read(copyBuffer, 0, toRead);
            if (bytesRead <= 0)
            {
                throw new EndOfStreamException(
                    $"Unexpected end of file while packing '{sourceFilePath}' (expected {fileLength} bytes, read {fileLength - remaining}).");
            }

            tarOutput.Write(copyBuffer, 0, bytesRead);
            remaining -= bytesRead;
        }

        WriteTarPadding(tarOutput, fileLength);
    }

    private static void WriteTarEntryHeaderWithOptionalPax(
        Stream tarOutput,
        string guid,
        ReadOnlySpan<char> entrySuffix,
        long entrySize,
        long modTimeUnixSeconds)
    {
        if (entrySize <= MaxUstarFileSize)
        {
            WriteUstarHeaderBlock(tarOutput, ReadOnlySpan<char>.Empty, guid, entrySuffix, entrySize, modTimeUnixSeconds, (byte)'0');
            return;
        }

        // POSIX.1-2001 PAX extended header overriding entry size for files >= 8 GiB.
        var sizeDecimal = entrySize.ToString(CultureInfo.InvariantCulture);
        int baseLen = 1 + 5 + sizeDecimal.Length + 1; // " " + "size=" + digits + "\n"
        int totalLen = baseLen + CountDecimalDigits(baseLen);
        while (totalLen != baseLen + CountDecimalDigits(totalLen))
        {
            totalLen = baseLen + CountDecimalDigits(totalLen);
        }

        string paxRecord = string.Create(CultureInfo.InvariantCulture, $"{totalLen} size={sizeDecimal}\n");
        Span<byte> paxBytes = stackalloc byte[64];
        int paxByteLen = Encoding.ASCII.GetBytes(paxRecord, paxBytes);

        WriteUstarHeaderBlock(tarOutput, "PaxHeaders.0/", guid, entrySuffix, paxByteLen, modTimeUnixSeconds, (byte)'x');
        tarOutput.Write(paxBytes[..paxByteLen]);
        WriteTarPadding(tarOutput, paxByteLen);

        WriteUstarHeaderBlock(tarOutput, ReadOnlySpan<char>.Empty, guid, entrySuffix, 0L, modTimeUnixSeconds, (byte)'0');
    }

    private static void WriteUstarHeaderBlock(
        Stream tarOutput,
        ReadOnlySpan<char> namePrefix,
        string guid,
        ReadOnlySpan<char> nameSuffix,
        long entrySize,
        long modTimeUnixSeconds,
        byte typeFlag)
    {
        Span<byte> header = stackalloc byte[TarBlockSize];
        header.Clear();

        // 0..99: entry name (ASCII, NUL-padded)
        int namePos = 0;
        for (int i = 0; i < namePrefix.Length && namePos < 100; i++) header[namePos++] = (byte)namePrefix[i];
        for (int i = 0; i < guid.Length && namePos < 100; i++) header[namePos++] = (byte)guid[i];
        for (int i = 0; i < nameSuffix.Length && namePos < 100; i++) header[namePos++] = (byte)nameSuffix[i];

        // 100..107: mode (0644), 108..115: uid (0), 116..123: gid (0)
        WriteOctalField(header.Slice(100, 8), (long)StandardEntryMode);
        WriteOctalField(header.Slice(108, 8), 0L);
        WriteOctalField(header.Slice(116, 8), 0L);

        // 124..135: size (11 octal digits + NUL), 136..147: mtime (11 octal digits + NUL)
        WriteOctalField(header.Slice(124, 12), entrySize);
        WriteOctalField(header.Slice(136, 12), modTimeUnixSeconds);

        // 148..155: chksum field must be 8 ASCII spaces during checksum computation
        header.Slice(148, 8).Fill((byte)' ');

        // 156: typeflag ('0' regular file, 'x' PAX extended header)
        header[156] = typeFlag;

        // 257..262: magic ("ustar\0"), 263..264: version ("00")
        header[257] = (byte)'u';
        header[258] = (byte)'s';
        header[259] = (byte)'t';
        header[260] = (byte)'a';
        header[261] = (byte)'r';
        header[262] = 0;
        header[263] = (byte)'0';
        header[264] = (byte)'0';

        // 329..336: devmajor ("0000000\0"), 337..344: devminor ("0000000\0")
        WriteOctalField(header.Slice(329, 8), 0L);
        WriteOctalField(header.Slice(337, 8), 0L);

        uint checksum = 0;
        for (int i = 0; i < TarBlockSize; i++)
        {
            checksum += header[i];
        }

        // POSIX USTAR checksum format: 6 octal digits + NUL + space
        WriteOctalField(header.Slice(148, 7), checksum);
        header[155] = (byte)' ';

        tarOutput.Write(header);
    }

    private static void WriteOctalField(Span<byte> destination, long value)
    {
        int digitCount = destination.Length - 1;
        destination[digitCount] = 0;
        ulong remaining = (ulong)Math.Max(0L, value);
        for (int i = digitCount - 1; i >= 0; i--)
        {
            destination[i] = (byte)('0' + (remaining & 7UL));
            remaining >>= 3;
        }
    }

    private static void WriteTarPadding(Stream tarOutput, long dataLength)
    {
        int remainder = (int)(dataLength & (TarBlockSize - 1));
        if (remainder != 0)
        {
            tarOutput.Write(TarZeroBlocks, 0, TarBlockSize - remainder);
        }
    }

    private static int CountDecimalDigits(int value)
    {
        int digits = 1;
        int n = value;
        while (n >= 10)
        {
            n /= 10;
            digits++;
        }
        return digits;
    }

    private static string? BuildUnityAssetPathname(string assetsRootDir, string targetFullPath)
    {
        var rel = Path.GetRelativePath(assetsRootDir, targetFullPath);
        if (string.IsNullOrWhiteSpace(rel) || rel == ".")
        {
            return null;
        }

        var posix = rel.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(posix) || ContainsPathTraversal(posix))
        {
            return null;
        }

        return "Assets/" + posix;
    }

    private static bool IsUnderScriptsSubtree(string unityPathname)
    {
        return string.Equals(unityPathname, "Assets/Scripts", StringComparison.OrdinalIgnoreCase)
            || unityPathname.StartsWith("Assets/Scripts/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsPathTraversal(string posixPath)
    {
        if (posixPath.Contains('\0'))
        {
            return true;
        }

        var segments = posixPath.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] == "..")
            {
                return true;
            }
        }

        return false;
    }

    private static string EnsureTrailingSeparator(string fullDirPath)
    {
        var trimmed = fullDirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed + Path.DirectorySeparatorChar;
    }

    private static bool IsPathStrictlyConfined(string rootWithSep, string candidateFullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return candidateFullPath.StartsWith(rootWithSep, comparison);
    }

    private static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return false;
            }

            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return !string.IsNullOrEmpty(info.LinkTarget);
        }
        catch
        {
            return true;
        }
    }

    private static string ReadEntryUtf8Text(Stream? dataStream)
    {
        if (dataStream == null)
        {
            return string.Empty;
        }

        using var sr = new StreamReader(dataStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        return sr.ReadToEnd().Trim('\r', '\n');
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static ExportReport BuildExportReport(
        UnityPackageExportOptions options,
        string outputPath,
        ExportOutcomeStatus status,
        long elapsedMs,
        int exportedCount,
        int skippedCount,
        int failedCount,
        int cancelledCount,
        List<ExportDiagnostic> diagnostics)
    {
        var identity = ExportBuildIdentity.Resolve(typeof(UnityPackageExporterService).Assembly);
        var outputDir = string.Empty;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            try
            {
                outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;
            }
            catch
            {
                outputDir = string.Empty;
            }
        }

        return new ExportReport
        {
            Operation = "UnityPackageExport",
            Status = status,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            InputPath = options.SourceProjectOrAssetsDirectory ?? string.Empty,
            OutputDirectory = outputDir,
            Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["compressionLevel"] = options.CompressionLevel.ToString(),
                ["includeScripts"] = options.IncludeScripts.ToString(),
                ["outputPackagePath"] = outputPath ?? string.Empty,
                ["overwriteExisting"] = options.OverwriteExisting.ToString()
            },
            ExportedCount = exportedCount,
            SkippedCount = skippedCount,
            PartialCount = 0,
            FailedCount = failedCount,
            CancelledCount = cancelledCount,
            Diagnostics = new List<ExportDiagnostic>(diagnostics)
        };
    }

    private static UnityPackageExportResult BuildFailure(
        UnityPackageExportOptions options,
        string outputPath,
        string errorMessage,
        long elapsedMs,
        List<string> warnings,
        List<ExportDiagnostic> diagnostics,
        int skippedCount = 0,
        int failedCount = 0,
        string code = "PackageExportError")
    {
        var effectiveFailedCount = Math.Max(1, failedCount);
        bool hasFailureDiag = false;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Outcome == ExportItemOutcome.Failed)
            {
                hasFailureDiag = true;
                break;
            }
        }

        if (!hasFailureDiag)
        {
            diagnostics.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Error,
                Outcome = ExportItemOutcome.Failed,
                Code = code,
                AssetType = "UnityPackage",
                AssetName = string.IsNullOrWhiteSpace(outputPath) ? string.Empty : Path.GetFileName(outputPath),
                SourceFile = options.SourceProjectOrAssetsDirectory ?? string.Empty,
                Message = errorMessage
            });
        }

        var report = BuildExportReport(
            options,
            outputPath,
            ExportOutcomeStatus.Failed,
            elapsedMs,
            exportedCount: 0,
            skippedCount: skippedCount,
            failedCount: effectiveFailedCount,
            cancelledCount: 0,
            diagnostics);

        return new UnityPackageExportResult
        {
            Success = false,
            Status = ExportOutcomeStatus.Failed,
            IsPartial = false,
            OutputPackagePath = outputPath ?? string.Empty,
            SkippedEntriesCount = skippedCount,
            FailedEntriesCount = effectiveFailedCount,
            ElapsedMs = elapsedMs,
            Warnings = warnings,
            Diagnostics = diagnostics,
            Report = report,
            ErrorMessage = errorMessage
        };
    }

    private static UnityPackageExportResult BuildCancelled(
        UnityPackageExportOptions options,
        string outputPath,
        long elapsedMs,
        List<string> warnings,
        List<ExportDiagnostic> diagnostics,
        int skippedCount,
        int failedCount)
    {
        const string message = "Unity package export cancelled.";
        diagnostics.Add(new ExportDiagnostic
        {
            Severity = ExportDiagnosticSeverity.Warning,
            Outcome = ExportItemOutcome.Cancelled,
            Code = "ExportCancelled",
            AssetType = "UnityPackage",
            AssetName = string.IsNullOrWhiteSpace(outputPath) ? string.Empty : Path.GetFileName(outputPath),
            SourceFile = options.SourceProjectOrAssetsDirectory ?? string.Empty,
            Message = message
        });

        var report = BuildExportReport(
            options,
            outputPath,
            ExportOutcomeStatus.Cancelled,
            elapsedMs,
            exportedCount: 0,
            skippedCount: skippedCount,
            failedCount: failedCount,
            cancelledCount: 1,
            diagnostics);

        return new UnityPackageExportResult
        {
            Success = false,
            Status = ExportOutcomeStatus.Cancelled,
            IsPartial = false,
            OutputPackagePath = outputPath ?? string.Empty,
            SkippedEntriesCount = skippedCount,
            FailedEntriesCount = failedCount,
            ElapsedMs = elapsedMs,
            Warnings = warnings,
            Diagnostics = diagnostics,
            Report = report,
            ErrorMessage = message
        };
    }
}
