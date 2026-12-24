using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Analysis
{
    public enum BuildDiffChangeKind
    {
        Unchanged = 0,
        Added = 1,
        Removed = 2,
        Modified = 3,
        Moved = 4,
        Relocated = 5
    }

    public sealed class BuildDiffFileEntry
    {
        public string RelativePath { get; init; } = string.Empty;
        public BuildDiffChangeKind ChangeKind { get; init; }
        public ProjectFileKind FileKind { get; init; }
        public long BaselineSize { get; init; }
        public long TargetSize { get; init; }
        public long SizeDelta => TargetSize - BaselineSize;
        public long BaselineLastWriteUtcTicks { get; init; }
        public long TargetLastWriteUtcTicks { get; init; }
        public ulong BaselineSampleHash { get; init; }
        public ulong TargetSampleHash { get; init; }
        public string Detail { get; init; } = string.Empty;
    }

    public sealed class BuildDiffAssetEntry
    {
        public BuildDiffChangeKind ChangeKind { get; init; }
        public string AssetUniqueId { get; init; } = string.Empty;
        public string BaselineAssetUniqueId { get; init; } = string.Empty;
        public string TargetAssetUniqueId { get; init; } = string.Empty;
        public long PathId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string BaselineName { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public ClassIDType BaselineType { get; init; }
        public ClassIDType TargetType { get; init; }
        public string SerializedFileName { get; init; } = string.Empty;
        public string BaselineSerializedFileName { get; init; } = string.Empty;
        public string TargetSerializedFileName { get; init; } = string.Empty;
        public string BaselineOriginalPath { get; init; } = string.Empty;
        public string TargetOriginalPath { get; init; } = string.Empty;
        public string BaselineContainer { get; init; } = string.Empty;
        public string TargetContainer { get; init; } = string.Empty;
        public long BaselineByteSize { get; init; }
        public long TargetByteSize { get; init; }
        public long SizeDelta => TargetByteSize - BaselineByteSize;
        public long BaselineByteStart { get; init; }
        public long TargetByteStart { get; init; }
        public bool IsRelocated { get; init; }
        public bool ContentVerified { get; init; }
        public string Detail { get; init; } = string.Empty;
    }

    public sealed class BuildDiffReport
    {
        public string BaselineLabel { get; init; } = string.Empty;
        public string TargetLabel { get; init; } = string.Empty;
        public DateTime GeneratedUtc { get; init; } = DateTime.UtcNow;
        public long ElapsedMs { get; init; }
        public bool HasAssetLevelDiff { get; init; }
        public string AssetDiffNote { get; init; } = string.Empty;
        public BuildDiffContentCheck ContentCheck { get; init; }
        public string ContentScopeNote { get; init; } = string.Empty;
        public int ContentVerifiedAssets { get; init; }
        public int ContentUnverifiedAssets { get; init; }

        public int AddedFiles { get; init; }
        public int RemovedFiles { get; init; }
        public int ModifiedFiles { get; init; }
        public int UnchangedFiles { get; init; }
        public int TotalBaselineFiles { get; init; }
        public int TotalTargetFiles { get; init; }
        public long TotalBaselineBytes { get; init; }
        public long TotalTargetBytes { get; init; }
        public long NetFileSizeDeltaBytes => TotalTargetBytes - TotalBaselineBytes;

        public int AddedAssets { get; init; }
        public int RemovedAssets { get; init; }
        public int ModifiedAssets { get; init; }
        public int MovedAssets { get; init; }
        public int RelocatedAssets { get; init; }
        public int UnchangedAssets { get; init; }
        public int TotalBaselineAssets { get; init; }
        public int TotalTargetAssets { get; init; }

        public IReadOnlyList<BuildDiffFileEntry> FileEntries { get; init; } = Array.Empty<BuildDiffFileEntry>();
        public IReadOnlyList<BuildDiffAssetEntry> AssetEntries { get; init; } = Array.Empty<BuildDiffAssetEntry>();
    }

    public static class BuildDiffService
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create(",\"\r\n");

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        internal const string MetadataOnlyScopeNote =
            "Content not verified: assets were matched by name, type, size and container only, and files by size, timestamp and a sampled hash. Turn on \"Verify content\" to compare the real bytes.";

        internal const string FullContentScopeNote =
            "Content verified: files with the same size were compared byte by byte. For assets, whole source files and sibling .resS/.resource files were compared first and only containers that differ were opened; every serialized Unity asset class (including MonoBehaviour, Material, Shader, Sprite, AnimationClip, Font, TextAsset, Texture2D, AudioClip, Mesh, and VideoClip) was verified by SHA-256 over its full serialized bytes plus any .resS/.resource streamed ranges. A changed dependency (for example a texture used by a material) is reported on that dependency, not on the assets that reference it.";

        public static BuildDiffReport CompareFolders(
            string baselineFolder,
            string targetFolder,
            SQLiteProjectIndexCache? sqliteCache = null,
            ProjectIndex? loadedBaselineIndex = null,
            CancellationToken ct = default)
        {
            return CompareFolders(baselineFolder, targetFolder, sqliteCache, loadedBaselineIndex, BuildDiffContentCheck.MetadataOnly, ct);
        }

        public static BuildDiffReport CompareFolders(
            string baselineFolder,
            string targetFolder,
            SQLiteProjectIndexCache? sqliteCache,
            ProjectIndex? loadedBaselineIndex,
            BuildDiffContentCheck contentCheck,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(baselineFolder))
            {
                throw new ArgumentException("Baseline folder path must not be empty.", nameof(baselineFolder));
            }

            if (string.IsNullOrWhiteSpace(targetFolder))
            {
                throw new ArgumentException("Target folder path must not be empty.", nameof(targetFolder));
            }

            if (!Directory.Exists(baselineFolder))
            {
                throw new DirectoryNotFoundException($"Baseline folder not found: {baselineFolder}");
            }

            if (!Directory.Exists(targetFolder))
            {
                throw new DirectoryNotFoundException($"Target folder not found: {targetFolder}");
            }

            var sw = Stopwatch.StartNew();
            ct.ThrowIfCancellationRequested();

            var baselineScan = ProjectScanner.ScanFolder(baselineFolder, ct);
            ct.ThrowIfCancellationRequested();
            var targetScan = ProjectScanner.ScanFolder(targetFolder, ct);
            ct.ThrowIfCancellationRequested();

            var caseSensitive = sqliteCache?.CaseSensitivePaths ?? OperatingSystem.IsLinux();
            var filteredBaselineFiles = FilterRelevantScanFiles(baselineScan.Files, targetScan.Files);
            var filteredTargetFiles = FilterRelevantScanFiles(targetScan.Files, baselineScan.Files);

            var verifyContent = contentCheck == BuildDiffContentCheck.FullContent;
            var fileEntries = DiffScannedFiles(
                baselineScan.RootPath,
                filteredBaselineFiles,
                targetScan.RootPath,
                filteredTargetFiles,
                caseSensitive,
                verifyContent,
                ct,
                out var fileCounts,
                out var baselineBytes,
                out var targetBytes);

            var hasAssetDiff = false;
            var baselineCount = 0;
            var targetCount = 0;
            IReadOnlyList<BuildDiffAssetEntry> assetEntries = Array.Empty<BuildDiffAssetEntry>();
            AssetDiffCounts assetCounts = default;
            string assetDiffNote;

            var verifier = verifyContent ? new BuildDiffContentVerifier(caseSensitive) : null;
            if (loadedBaselineIndex != null && loadedBaselineIndex.Count > 0)
            {
                baselineCount = loadedBaselineIndex.Count;
                if (sqliteCache != null)
                {
                    var targetSig = sqliteCache.GetFolderSignature(targetScan);
                    var matcher = new StreamingAssetSnapshotMatcher(verifier, ct, baselineCount);
                    var targetOk = sqliteCache.StreamAssetDiffSnapshots(
                        targetFolder,
                        targetSig,
                        matcher.AddTarget,
                        out var targetSource,
                        out _,
                        out var targetNote,
                        out targetCount,
                        ct);

                    if (targetOk)
                    {
                        var arena = loadedBaselineIndex.Arena;
                        for (var i = 0; i < arena.Count; i++)
                        {
                            if ((i & 0xFFF) == 0)
                            {
                                ct.ThrowIfCancellationRequested();
                            }

                            var origin = arena.GetOrigin(i);
                            matcher.ProcessBaseline(new BuildDiffAssetSnapshot(
                                AssetUniqueId: arena.GetUniqueId(i),
                                SerializedFileName: origin.SerializedFileName,
                                OriginalPath: origin.OriginalPath,
                                PathId: arena.GetPathId(i),
                                Name: arena.GetName(i),
                                Type: arena.GetType(i),
                                Container: arena.GetContainer(i),
                                ByteStart: arena.GetByteStart(i),
                                ByteSize: arena.GetByteSize(i)));
                        }

                        assetEntries = matcher.Complete(out assetCounts);
                        hasAssetDiff = true;
                        assetDiffNote = $"Asset-level diff computed: {baselineCount:N0} baseline (LoadedIndex) vs {targetCount:N0} target ({targetSource}).";
                    }
                    else
                    {
                        assetDiffNote = $"File-level diff only (open and index both folders to enable asset-level diff). Target: {targetNote}";
                    }
                }
                else
                {
                    assetDiffNote = "File-level diff only (open and index both folders to enable asset-level diff). Target: No SQLite index cache was provided for target folder.";
                }
            }
            else if (sqliteCache != null)
            {
                var targetSig = sqliteCache.GetFolderSignature(targetScan);
                var matcher = new StreamingAssetSnapshotMatcher(verifier, ct);
                var targetOk = sqliteCache.StreamAssetDiffSnapshots(
                    targetFolder,
                    targetSig,
                    matcher.AddTarget,
                    out var targetSource,
                    out _,
                    out var targetNote,
                    out targetCount,
                    ct);

                ct.ThrowIfCancellationRequested();
                var baselineSig = sqliteCache.GetFolderSignature(baselineScan);
                if (targetOk)
                {
                    var baselineOk = sqliteCache.StreamAssetDiffSnapshots(
                        baselineFolder,
                        baselineSig,
                        matcher.ProcessBaseline,
                        out var baselineSource,
                        out _,
                        out var baselineNote,
                        out baselineCount,
                        ct);

                    if (baselineOk)
                    {
                        assetEntries = matcher.Complete(out assetCounts);
                        hasAssetDiff = true;
                        assetDiffNote = $"Asset-level diff computed: {baselineCount:N0} baseline ({baselineSource}) vs {targetCount:N0} target ({targetSource}).";
                    }
                    else
                    {
                        assetDiffNote = $"File-level diff only (open and index both folders to enable asset-level diff). Baseline: {baselineNote}";
                    }
                }
                else
                {
                    var baselineOk = sqliteCache.StreamAssetDiffSnapshots(
                        baselineFolder,
                        baselineSig,
                        static _ => { },
                        out _,
                        out _,
                        out var baselineNote,
                        out _,
                        ct);

                    var missingReasons = new List<string>(2);
                    if (!baselineOk)
                    {
                        missingReasons.Add($"Baseline: {baselineNote}");
                    }
                    missingReasons.Add($"Target: {targetNote}");
                    assetDiffNote = "File-level diff only (open and index both folders to enable asset-level diff). " + string.Join(" ", missingReasons);
                }
            }
            else
            {
                assetDiffNote = "File-level diff only (open and index both folders to enable asset-level diff). Baseline: No SQLite index cache or loaded ProjectIndex was provided for baseline folder. Target: No SQLite index cache was provided for target folder.";
            }

            sw.Stop();
            return new BuildDiffReport
            {
                BaselineLabel = baselineFolder,
                TargetLabel = targetFolder,
                GeneratedUtc = DateTime.UtcNow,
                ElapsedMs = sw.ElapsedMilliseconds,
                HasAssetLevelDiff = hasAssetDiff,
                AssetDiffNote = assetDiffNote,
                ContentCheck = contentCheck,
                ContentScopeNote = verifyContent ? FullContentScopeNote : MetadataOnlyScopeNote,
                ContentVerifiedAssets = assetCounts.ContentVerified,
                ContentUnverifiedAssets = assetCounts.ContentUnverified,
                AddedFiles = fileCounts.Added,
                RemovedFiles = fileCounts.Removed,
                ModifiedFiles = fileCounts.Modified,
                UnchangedFiles = fileCounts.Unchanged,
                TotalBaselineFiles = filteredBaselineFiles.Count,
                TotalTargetFiles = filteredTargetFiles.Count,
                TotalBaselineBytes = baselineBytes,
                TotalTargetBytes = targetBytes,
                AddedAssets = assetCounts.Added,
                RemovedAssets = assetCounts.Removed,
                ModifiedAssets = assetCounts.Modified,
                MovedAssets = assetCounts.Moved,
                RelocatedAssets = assetCounts.Relocated,
                UnchangedAssets = assetCounts.Unchanged,
                TotalBaselineAssets = hasAssetDiff ? baselineCount : 0,
                TotalTargetAssets = hasAssetDiff ? targetCount : 0,
                FileEntries = fileEntries,
                AssetEntries = assetEntries
            };
        }

        public static BuildDiffReport CompareAssetSnapshots(
            string baselineLabel,
            IReadOnlyList<BuildDiffAssetSnapshot> baseline,
            string targetLabel,
            IReadOnlyList<BuildDiffAssetSnapshot> target,
            IReadOnlyList<ScannedFileInfo>? baselineFiles = null,
            IReadOnlyList<ScannedFileInfo>? targetFiles = null)
        {
            return CompareAssetSnapshots(
                baselineLabel,
                baseline,
                targetLabel,
                target,
                baselineFiles,
                targetFiles,
                CancellationToken.None);
        }

        public static BuildDiffReport CompareAssetSnapshots(
            string baselineLabel,
            IReadOnlyList<BuildDiffAssetSnapshot> baseline,
            string targetLabel,
            IReadOnlyList<BuildDiffAssetSnapshot> target,
            IReadOnlyList<ScannedFileInfo>? baselineFiles,
            IReadOnlyList<ScannedFileInfo>? targetFiles,
            CancellationToken ct)
        {
            return CompareAssetSnapshots(baselineLabel, baseline, targetLabel, target, baselineFiles, targetFiles, BuildDiffContentCheck.MetadataOnly, ct);
        }

        public static BuildDiffReport CompareAssetSnapshots(
            string baselineLabel,
            IReadOnlyList<BuildDiffAssetSnapshot> baseline,
            string targetLabel,
            IReadOnlyList<BuildDiffAssetSnapshot> target,
            IReadOnlyList<ScannedFileInfo>? baselineFiles,
            IReadOnlyList<ScannedFileInfo>? targetFiles,
            BuildDiffContentCheck contentCheck,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);

            var sw = Stopwatch.StartNew();
            ct.ThrowIfCancellationRequested();

            IReadOnlyList<BuildDiffFileEntry> fileEntries = Array.Empty<BuildDiffFileEntry>();
            FileDiffCounts fileCounts = default;
            long baselineBytes = 0;
            long targetBytes = 0;
            var totalBaselineFiles = 0;
            var totalTargetFiles = 0;
            var verifyContent = contentCheck == BuildDiffContentCheck.FullContent;

            if (baselineFiles != null || targetFiles != null)
            {
                var safeBaseFiles = baselineFiles ?? Array.Empty<ScannedFileInfo>();
                var safeTargetFiles = targetFiles ?? Array.Empty<ScannedFileInfo>();
                var filteredBase = FilterRelevantScanFiles(safeBaseFiles, safeTargetFiles);
                var filteredTarget = FilterRelevantScanFiles(safeTargetFiles, safeBaseFiles);
                totalBaselineFiles = filteredBase.Count;
                totalTargetFiles = filteredTarget.Count;

                var baseRoot = Directory.Exists(baselineLabel) ? baselineLabel : string.Empty;
                var targetRoot = Directory.Exists(targetLabel) ? targetLabel : string.Empty;
                fileEntries = DiffScannedFiles(
                    baseRoot,
                    filteredBase,
                    targetRoot,
                    filteredTarget,
                    OperatingSystem.IsLinux(),
                    verifyContent,
                    ct,
                    out fileCounts,
                    out baselineBytes,
                    out targetBytes);
            }

            var verifier = verifyContent ? new BuildDiffContentVerifier(OperatingSystem.IsLinux()) : null;
            var assetEntries = DiffAssetSnapshotsCore(baseline, target, verifier, ct, out var assetCounts);
            sw.Stop();

            return new BuildDiffReport
            {
                BaselineLabel = baselineLabel ?? string.Empty,
                TargetLabel = targetLabel ?? string.Empty,
                GeneratedUtc = DateTime.UtcNow,
                ElapsedMs = sw.ElapsedMilliseconds,
                HasAssetLevelDiff = true,
                AssetDiffNote = $"Compared {baseline.Count:N0} baseline asset(s) vs {target.Count:N0} target asset(s).",
                ContentCheck = contentCheck,
                ContentScopeNote = verifyContent ? FullContentScopeNote : MetadataOnlyScopeNote,
                ContentVerifiedAssets = assetCounts.ContentVerified,
                ContentUnverifiedAssets = assetCounts.ContentUnverified,
                AddedFiles = fileCounts.Added,
                RemovedFiles = fileCounts.Removed,
                ModifiedFiles = fileCounts.Modified,
                UnchangedFiles = fileCounts.Unchanged,
                TotalBaselineFiles = totalBaselineFiles,
                TotalTargetFiles = totalTargetFiles,
                TotalBaselineBytes = baselineBytes,
                TotalTargetBytes = targetBytes,
                AddedAssets = assetCounts.Added,
                RemovedAssets = assetCounts.Removed,
                ModifiedAssets = assetCounts.Modified,
                MovedAssets = assetCounts.Moved,
                RelocatedAssets = assetCounts.Relocated,
                UnchangedAssets = assetCounts.Unchanged,
                TotalBaselineAssets = baseline.Count,
                TotalTargetAssets = target.Count,
                FileEntries = fileEntries,
                AssetEntries = assetEntries
            };
        }

        public static List<BuildDiffAssetSnapshot> ExtractSnapshotsFromProjectIndex(
            ProjectIndex projectIndex,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(projectIndex);

            var arena = projectIndex.Arena;
            var count = arena.Count;
            var result = new List<BuildDiffAssetSnapshot>(count);
            for (var i = 0; i < count; i++)
            {
                if ((i & 0xFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                var origin = arena.GetOrigin(i);
                result.Add(new BuildDiffAssetSnapshot(
                    AssetUniqueId: arena.GetUniqueId(i),
                    SerializedFileName: origin.SerializedFileName,
                    OriginalPath: origin.OriginalPath,
                    PathId: arena.GetPathId(i),
                    Name: arena.GetName(i),
                    Type: arena.GetType(i),
                    Container: arena.GetContainer(i),
                    ByteStart: arena.GetByteStart(i),
                    ByteSize: arena.GetByteSize(i)));
            }

            return result;
        }

        public static SemanticBuildDiffReport CompareFoldersSemantically(
            string baselineFolder,
            string targetFolder,
            SemanticBuildDiffOptions? options = null,
            CancellationToken ct = default)
        {
            return AssetSemanticDiffService.CompareBuilds(
                baselineFolder,
                targetFolder,
                baselineLabel: null,
                targetLabel: null,
                options: options,
                ct: ct);
        }

        public static DuplicateDetectionReport DetectDuplicatesInFolder(
            string folderPath,
            DuplicateDetectionOptions? options = null,
            CancellationToken ct = default)
        {
            return AssetDuplicateDetector.DetectFromDirectory(folderPath, options, ct);
        }

        public static void ExportJson(BuildDiffReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(outputPath));
            }

            EnsureParentDirectory(outputPath);
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            JsonSerializer.Serialize(stream, report, JsonOptions);
        }

        internal static void ExportJson(SnapshotBuildComparisonReport report, string outputPath)
        {
            report.ExportJson(outputPath, indented: true);
        }

        public static void ExportCsv(BuildDiffReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(outputPath));
            }

            EnsureParentDirectory(outputPath);
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 65536);
            writer.WriteLine("Scope,ChangeKind,Type,NameOrPath,PathID,BaselineSource,TargetSource,BaselineBytes,TargetBytes,SizeDelta,Detail");

            for (var i = 0; i < report.FileEntries.Count; i++)
            {
                var f = report.FileEntries[i];
                WriteCsvRow11(
                    writer,
                    "File",
                    f.ChangeKind.ToString(),
                    f.FileKind.ToString(),
                    f.RelativePath,
                    string.Empty,
                    f.ChangeKind == BuildDiffChangeKind.Added ? string.Empty : f.RelativePath,
                    f.ChangeKind == BuildDiffChangeKind.Removed ? string.Empty : f.RelativePath,
                    f.BaselineSize.ToString(CultureInfo.InvariantCulture),
                    f.TargetSize.ToString(CultureInfo.InvariantCulture),
                    f.SizeDelta.ToString(CultureInfo.InvariantCulture),
                    f.Detail);
            }

            for (var i = 0; i < report.AssetEntries.Count; i++)
            {
                var a = report.AssetEntries[i];
                WriteCsvRow11(
                    writer,
                    "Asset",
                    a.ChangeKind.ToString(),
                    a.TypeName,
                    a.Name,
                    a.PathId.ToString(CultureInfo.InvariantCulture),
                    a.BaselineSerializedFileName,
                    a.TargetSerializedFileName,
                    a.BaselineByteSize.ToString(CultureInfo.InvariantCulture),
                    a.TargetByteSize.ToString(CultureInfo.InvariantCulture),
                    a.SizeDelta.ToString(CultureInfo.InvariantCulture),
                    a.Detail);
            }
        }

        internal static void ExportCsv(SnapshotBuildComparisonReport report, string outputPath)
        {
            EnsureParentDirectory(outputPath);
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 65536);
            writer.WriteLine("Scope,ChangeKind,Type,NameOrPath,PathID,BaselineSource,TargetSource,BaselineBytes,TargetBytes,SizeDelta,Detail,Confidence,ChangedFields,SemanticChangeKind");

            for (var i = 0; i < report.FileDiffs.Count; i++)
            {
                var diff = report.FileDiffs[i];
                WriteCsvRow14(
                    writer,
                    "File",
                    diff.ChangeKind.ToString(),
                    (diff.TargetFile ?? diff.BaselineFile)!.ContainerKind,
                    diff.RelativePath,
                    string.Empty,
                    diff.BaselineFile?.RelativePath ?? string.Empty,
                    diff.TargetFile?.RelativePath ?? string.Empty,
                    (diff.BaselineFile?.FileSize ?? 0L).ToString(CultureInfo.InvariantCulture),
                    (diff.TargetFile?.FileSize ?? 0L).ToString(CultureInfo.InvariantCulture),
                    diff.SizeDelta.ToString(CultureInfo.InvariantCulture),
                    diff.Reason,
                    diff.Confidence.ToString(),
                    diff.ChangedFields,
                    diff.SemanticChangeKind.ToString());
            }

            for (var i = 0; i < report.AssetDiffs.Count; i++)
            {
                var diff = report.AssetDiffs[i];
                var baseline = diff.BaselineAsset;
                var target = diff.TargetAsset;
                var asset = (target ?? baseline)!;
                long baseBytes = baseline?.ByteSize ?? 0L;
                long targetBytes = target?.ByteSize ?? 0L;
                WriteCsvRow14(
                    writer,
                    "Asset",
                    diff.ChangeKind.ToString(),
                    asset.Type.ToString(),
                    asset.Name,
                    asset.PathId.ToString(CultureInfo.InvariantCulture),
                    baseline?.SerializedFileName ?? string.Empty,
                    target?.SerializedFileName ?? string.Empty,
                    baseBytes.ToString(CultureInfo.InvariantCulture),
                    targetBytes.ToString(CultureInfo.InvariantCulture),
                    (targetBytes - baseBytes).ToString(CultureInfo.InvariantCulture),
                    diff.Reason,
                    diff.Confidence.ToString(),
                    diff.ChangedFields,
                    diff.SemanticChangeKind.ToString());
            }
        }

        public static string FormatSummaryMarkdown(BuildDiffReport report)
        {
            ArgumentNullException.ThrowIfNull(report);

            var sb = new StringBuilder(1024);
            sb.AppendLine("# Build Diff Report");
            sb.AppendLine();
            sb.AppendLine($"- **Baseline**: `{report.BaselineLabel}`");
            sb.AppendLine($"- **Target**: `{report.TargetLabel}`");
            sb.AppendLine($"- **Generated (UTC)**: `{report.GeneratedUtc:O}`");
            sb.AppendLine($"- **Elapsed**: {report.ElapsedMs:N0} ms");
            sb.AppendLine($"- **Content check**: {report.ContentCheck} ({report.ContentVerifiedAssets:N0} asset(s) verified, {report.ContentUnverifiedAssets:N0} not verified)");
            if (!string.IsNullOrWhiteSpace(report.ContentScopeNote))
            {
                sb.AppendLine();
                sb.AppendLine($"> {report.ContentScopeNote}");
            }
            sb.AppendLine();

            sb.AppendLine("## File Diff Summary");
            sb.AppendLine();
            sb.AppendLine("| Metric | Count |");
            sb.AppendLine("| --- | ---: |");
            sb.AppendLine($"| Added | {report.AddedFiles:N0} |");
            sb.AppendLine($"| Removed | {report.RemovedFiles:N0} |");
            sb.AppendLine($"| Modified | {report.ModifiedFiles:N0} |");
            sb.AppendLine($"| Unchanged | {report.UnchangedFiles:N0} |");
            sb.AppendLine($"| Net Size Delta (bytes) | {FormatSignedBytes(report.NetFileSizeDeltaBytes)} |");
            sb.AppendLine();

            sb.AppendLine("## Asset Diff Summary");
            sb.AppendLine();
            if (!report.HasAssetLevelDiff)
            {
                sb.AppendLine($"> {report.AssetDiffNote}");
            }
            else
            {
                sb.AppendLine("| Metric | Count |");
                sb.AppendLine("| --- | ---: |");
                sb.AppendLine($"| Added | {report.AddedAssets:N0} |");
                sb.AppendLine($"| Removed | {report.RemovedAssets:N0} |");
                sb.AppendLine($"| Modified | {report.ModifiedAssets:N0} |");
                sb.AppendLine($"| Moved | {report.MovedAssets:N0} |");
                sb.AppendLine($"| Relocated | {report.RelocatedAssets:N0} |");
                sb.AppendLine($"| Unchanged | {report.UnchangedAssets:N0} |");
            }

            var changedAssets = report.AssetEntries
                .Where(static a => a.ChangeKind != BuildDiffChangeKind.Unchanged)
                .Take(25)
                .ToList();
            if (changedAssets.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Top Asset Changes");
                sb.AppendLine();
                sb.AppendLine("| Change | Type | Name | PathID | Source | Detail |");
                sb.AppendLine("| --- | --- | --- | ---: | --- | --- |");
                foreach (var a in changedAssets)
                {
                    sb.AppendLine($"| {a.ChangeKind} | {EscapeMarkdownCell(a.TypeName)} | {EscapeMarkdownCell(a.Name)} | {a.PathId} | {EscapeMarkdownCell(a.SerializedFileName)} | {EscapeMarkdownCell(a.Detail)} |");
                }
            }

            return sb.ToString();
        }

        private static IReadOnlyList<ScannedFileInfo> FilterRelevantScanFiles(
            IReadOnlyList<ScannedFileInfo> files,
            IReadOnlyList<ScannedFileInfo> peerFiles)
        {
            var anyUnityAssets = files.Any(SQLiteProjectIndexCache.IsIndexRelevantScanFile)
                || peerFiles.Any(SQLiteProjectIndexCache.IsIndexRelevantScanFile);
            if (!anyUnityAssets)
            {
                return files;
            }

            var filtered = new List<ScannedFileInfo>(files.Count);
            for (var i = 0; i < files.Count; i++)
            {
                if (SQLiteProjectIndexCache.IsIndexRelevantScanFile(files[i]))
                {
                    filtered.Add(files[i]);
                }
            }

            return filtered;
        }

        private static List<BuildDiffFileEntry> DiffScannedFiles(
            string baselineRoot,
            IReadOnlyList<ScannedFileInfo> baselineFiles,
            string targetRoot,
            IReadOnlyList<ScannedFileInfo> targetFiles,
            bool caseSensitive,
            bool verifyContent,
            CancellationToken ct,
            out FileDiffCounts counts,
            out long totalBaselineBytes,
            out long totalTargetBytes)
        {
            counts = default;
            totalBaselineBytes = 0;
            totalTargetBytes = 0;

            var comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var baselineMap = new Dictionary<string, (string DisplayPath, ScannedFileInfo Info)>(baselineFiles.Count, comparer);
            var targetMap = new Dictionary<string, (string DisplayPath, ScannedFileInfo Info)>(targetFiles.Count, comparer);

            var baseRootNorm = string.IsNullOrWhiteSpace(baselineRoot)
                ? string.Empty
                : SQLiteProjectIndexCache.TrimTrailingDirectorySeparatorsPreservingRoot(baselineRoot);
            var targetRootNorm = string.IsNullOrWhiteSpace(targetRoot)
                ? string.Empty
                : SQLiteProjectIndexCache.TrimTrailingDirectorySeparatorsPreservingRoot(targetRoot);

            for (var i = 0; i < baselineFiles.Count; i++)
            {
                if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                var f = baselineFiles[i];
                if (f == null) continue;
                totalBaselineBytes += f.Size;
                var displayRel = GetDisplayRelativePath(baseRootNorm, f.Path);
                var key = SQLiteProjectIndexCache.NormalizeRelativeManifestPath(baseRootNorm, f.Path, caseSensitive);
                baselineMap[key] = (displayRel, f);
            }

            for (var i = 0; i < targetFiles.Count; i++)
            {
                if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                var f = targetFiles[i];
                if (f == null) continue;
                totalTargetBytes += f.Size;
                var displayRel = GetDisplayRelativePath(targetRootNorm, f.Path);
                var key = SQLiteProjectIndexCache.NormalizeRelativeManifestPath(targetRootNorm, f.Path, caseSensitive);
                targetMap[key] = (displayRel, f);
            }

            var entries = new List<BuildDiffFileEntry>(baselineMap.Count + targetMap.Count);

            foreach (var kvp in baselineMap)
            {
                ct.ThrowIfCancellationRequested();
                var (baseRel, baseInfo) = kvp.Value;
                if (!targetMap.TryGetValue(kvp.Key, out var targetPair))
                {
                    counts.Removed++;
                    entries.Add(new BuildDiffFileEntry
                    {
                        RelativePath = baseRel,
                        ChangeKind = BuildDiffChangeKind.Removed,
                        FileKind = baseInfo.Kind,
                        BaselineSize = baseInfo.Size,
                        TargetSize = 0,
                        BaselineLastWriteUtcTicks = baseInfo.LastWriteTimeUtcTicks,
                        BaselineSampleHash = baseInfo.ContentSampleHash,
                        Detail = $"Removed ({baseInfo.Size:N0} B)"
                    });
                    continue;
                }

                var (_, targetInfo) = targetPair;
                var diffs = new List<string>(4);
                if (baseInfo.Size != targetInfo.Size)
                {
                    diffs.Add($"Size {baseInfo.Size:N0} -> {targetInfo.Size:N0} ({FormatSignedBytes(targetInfo.Size - baseInfo.Size)})");
                }
                if (baseInfo.ContentSampleHash != targetInfo.ContentSampleHash)
                {
                    diffs.Add($"Hash {baseInfo.ContentSampleHash:x16} -> {targetInfo.ContentSampleHash:x16}");
                }
                if (baseInfo.LastWriteTimeUtcTicks != targetInfo.LastWriteTimeUtcTicks)
                {
                    diffs.Add("Timestamp changed");
                }
                if (baseInfo.Kind != targetInfo.Kind)
                {
                    diffs.Add($"Kind {baseInfo.Kind} -> {targetInfo.Kind}");
                }

                var unchangedDetail = "Unchanged (size, timestamp and sampled hash match; full content not verified)";
                if (verifyContent && baseInfo.Size == targetInfo.Size && baseInfo.Kind == targetInfo.Kind)
                {
                    var timestampOnly = baseInfo.LastWriteTimeUtcTicks != targetInfo.LastWriteTimeUtcTicks;
                    if (!BuildDiffContentVerifier.TryFilesHaveIdenticalBytes(baseInfo.Path, targetInfo.Path, ct, out var identicalBytes))
                    {
                        unchangedDetail = "Metadata unchanged (file content not verified: source file is no longer on disk)";
                    }
                    else if (identicalBytes)
                    {
                        diffs.Clear();
                        unchangedDetail = timestampOnly ? "Identical bytes (timestamp changed)" : "Identical bytes";
                    }
                    else if (baseInfo.ContentSampleHash == targetInfo.ContentSampleHash)
                    {
                        diffs.Insert(0, "Content changed (same size and sampled hash)");
                    }
                }

                if (diffs.Count > 0)
                {
                    counts.Modified++;
                    entries.Add(new BuildDiffFileEntry
                    {
                        RelativePath = targetPair.DisplayPath,
                        ChangeKind = BuildDiffChangeKind.Modified,
                        FileKind = targetInfo.Kind,
                        BaselineSize = baseInfo.Size,
                        TargetSize = targetInfo.Size,
                        BaselineLastWriteUtcTicks = baseInfo.LastWriteTimeUtcTicks,
                        TargetLastWriteUtcTicks = targetInfo.LastWriteTimeUtcTicks,
                        BaselineSampleHash = baseInfo.ContentSampleHash,
                        TargetSampleHash = targetInfo.ContentSampleHash,
                        Detail = string.Join("; ", diffs)
                    });
                }
                else
                {
                    counts.Unchanged++;
                    entries.Add(new BuildDiffFileEntry
                    {
                        RelativePath = targetPair.DisplayPath,
                        ChangeKind = BuildDiffChangeKind.Unchanged,
                        FileKind = targetInfo.Kind,
                        BaselineSize = baseInfo.Size,
                        TargetSize = targetInfo.Size,
                        BaselineLastWriteUtcTicks = baseInfo.LastWriteTimeUtcTicks,
                        TargetLastWriteUtcTicks = targetInfo.LastWriteTimeUtcTicks,
                        BaselineSampleHash = baseInfo.ContentSampleHash,
                        TargetSampleHash = targetInfo.ContentSampleHash,
                        Detail = unchangedDetail
                    });
                }
            }

            foreach (var kvp in targetMap)
            {
                ct.ThrowIfCancellationRequested();
                if (baselineMap.ContainsKey(kvp.Key))
                {
                    continue;
                }

                var (targetRel, targetInfo) = kvp.Value;
                counts.Added++;
                entries.Add(new BuildDiffFileEntry
                {
                    RelativePath = targetRel,
                    ChangeKind = BuildDiffChangeKind.Added,
                    FileKind = targetInfo.Kind,
                    BaselineSize = 0,
                    TargetSize = targetInfo.Size,
                    TargetLastWriteUtcTicks = targetInfo.LastWriteTimeUtcTicks,
                    TargetSampleHash = targetInfo.ContentSampleHash,
                    Detail = $"Added (+{targetInfo.Size:N0} B)"
                });
            }

            entries.Sort(static (a, b) =>
            {
                var cmp = GetChangeSortRank(a.ChangeKind).CompareTo(GetChangeSortRank(b.ChangeKind));
                if (cmp != 0) return cmp;
                return string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
            });

            return entries;
        }

        private static List<BuildDiffAssetEntry> DiffAssetSnapshotsCore(
            IReadOnlyList<BuildDiffAssetSnapshot> baseline,
            IReadOnlyList<BuildDiffAssetSnapshot> target,
            BuildDiffContentVerifier? verifier,
            CancellationToken ct,
            out AssetDiffCounts counts)
        {
            var matcher = new StreamingAssetSnapshotMatcher(verifier, ct, baseline.Count, target.Count);
            for (var i = 0; i < target.Count; i++)
            {
                if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                matcher.AddTarget(target[i]);
            }

            for (var i = 0; i < baseline.Count; i++)
            {
                if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                matcher.ProcessBaseline(baseline[i]);
            }

            return matcher.Complete(out counts);
        }

        private struct SnapshotBucket
        {
            public BuildDiffAssetSnapshot First;
            public Queue<BuildDiffAssetSnapshot>? Extra;

            public void Enqueue(BuildDiffAssetSnapshot snapshot)
            {
                Extra ??= new Queue<BuildDiffAssetSnapshot>(1);
                Extra.Enqueue(snapshot);
            }
        }

        private static ReadOnlySpan<char> FastTrim(string value)
        {
            var span = value.AsSpan();
            if (span.Length == 0
                || ((uint)(span[0] - 0x21) < (0x7F - 0x21) && (uint)(span[^1] - 0x21) < (0x7F - 0x21)))
            {
                return span;
            }

            return span.Trim();
        }

        private static int MixHash(int stringHash, long pathId)
        {
            ulong x = ((ulong)(uint)stringHash << 32) ^ (ulong)pathId;
            x ^= x >> 30;
            x *= 0xbf58476d1ce4e5b9UL;
            x ^= x >> 27;
            x *= 0x94d049bb133111ebUL;
            x ^= x >> 31;
            return (int)(x ^ (x >> 32));
        }

        private static int ComputeTrimmedIgnoreCaseHash(string value)
        {
            var span = FastTrim(value);
            return string.GetHashCode(span, StringComparison.OrdinalIgnoreCase);
        }

        private sealed class TrimmedFileAndPathComparer : IEqualityComparer<(string FileName, long PathId)>
        {
            private string? _lastFileName;
            private int _lastFileNameHash;

            public bool Equals((string FileName, long PathId) x, (string FileName, long PathId) y) =>
                x.PathId == y.PathId
                && (ReferenceEquals(x.FileName, y.FileName)
                    || FastTrim(x.FileName).Equals(FastTrim(y.FileName), StringComparison.OrdinalIgnoreCase));

            public int GetHashCode((string FileName, long PathId) obj)
            {
                int fileHash;
                if (ReferenceEquals(obj.FileName, _lastFileName))
                {
                    fileHash = _lastFileNameHash;
                }
                else
                {
                    fileHash = ComputeTrimmedIgnoreCaseHash(obj.FileName);
                    _lastFileName = obj.FileName;
                    _lastFileNameHash = fileHash;
                }

                return MixHash(fileHash, obj.PathId);
            }
        }

        private sealed class TrimmedMoveKeyComparer : IEqualityComparer<(long PathId, ClassIDType Type, string Name)>
        {
            private string? _lastName;
            private int _lastNameHash;

            public bool Equals((long PathId, ClassIDType Type, string Name) x, (long PathId, ClassIDType Type, string Name) y) =>
                x.PathId == y.PathId
                && x.Type == y.Type
                && (ReferenceEquals(x.Name, y.Name)
                    || FastTrim(x.Name).Equals(FastTrim(y.Name), StringComparison.OrdinalIgnoreCase));

            public int GetHashCode((long PathId, ClassIDType Type, string Name) obj)
            {
                int nameHash;
                if (ReferenceEquals(obj.Name, _lastName))
                {
                    nameHash = _lastNameHash;
                }
                else
                {
                    nameHash = ComputeTrimmedIgnoreCaseHash(obj.Name);
                    _lastName = obj.Name;
                    _lastNameHash = nameHash;
                }

                return MixHash(nameHash ^ ((int)obj.Type * 397), obj.PathId);
            }
        }

        private readonly record struct PendingContentCheck(
            int EntryIndex,
            BuildDiffAssetSnapshot Baseline,
            BuildDiffAssetSnapshot Target,
            bool IsMove,
            bool ByteStartShifted);

        private sealed class StreamingAssetSnapshotMatcher
        {
            private readonly BuildDiffContentVerifier? _verifier;
            private readonly CancellationToken _ct;
            private readonly Dictionary<(string FileName, long PathId), SnapshotBucket> _targetByFileAndPath;
            private readonly List<BuildDiffAssetSnapshot> _unmatchedBaseline = new();
            private readonly List<BuildDiffAssetEntry> _entries;
            private List<PendingContentCheck>? _pendingChecks;
            private AssetDiffCounts _counts;
            private int _baselineSeen;

            public StreamingAssetSnapshotMatcher(
                BuildDiffContentVerifier? verifier,
                CancellationToken ct,
                int expectedBaselineCount = 0,
                int expectedTargetCount = 0)
            {
                _verifier = verifier;
                _ct = ct;
                int targetCapacity = expectedTargetCount > 0 ? expectedTargetCount : expectedBaselineCount;
                int entryCapacity = Math.Max(expectedBaselineCount, expectedTargetCount);
                _targetByFileAndPath = new Dictionary<(string FileName, long PathId), SnapshotBucket>(
                    targetCapacity,
                    new TrimmedFileAndPathComparer());
                _entries = new List<BuildDiffAssetEntry>(entryCapacity);
            }

            public void AddTarget(BuildDiffAssetSnapshot target)
            {
                var key = (target.SerializedFileName ?? string.Empty, target.PathId);
                if (!_targetByFileAndPath.TryGetValue(key, out var bucket))
                {
                    _targetByFileAndPath[key] = new SnapshotBucket { First = target };
                    return;
                }

                bucket.Enqueue(target);
                _targetByFileAndPath[key] = bucket;
            }

            public void ProcessBaseline(BuildDiffAssetSnapshot baseline)
            {
                if ((_baselineSeen++ & 0xFFF) == 0)
                {
                    _ct.ThrowIfCancellationRequested();
                }

                var key = (baseline.SerializedFileName ?? string.Empty, baseline.PathId);
                if (!_targetByFileAndPath.TryGetValue(key, out var bucket))
                {
                    _unmatchedBaseline.Add(baseline);
                    return;
                }

                var target = bucket.First;
                if (bucket.Extra is { Count: > 0 } extra)
                {
                    bucket.First = extra.Dequeue();
                    _targetByFileAndPath[key] = bucket;
                }
                else
                {
                    _targetByFileAndPath.Remove(key);
                }

                var changes = DescribeAssetFieldChanges(baseline, target);
                var byteStartShifted = baseline.ByteStart >= 0 && target.ByteStart >= 0 && baseline.ByteStart != target.ByteStart;
                if (changes.Length > 0)
                {
                    _counts.Modified++;
                    var detail = byteStartShifted
                        ? $"{changes}; ByteStart: {baseline.ByteStart:N0} -> {target.ByteStart:N0}"
                        : changes;
                    _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Modified, baseline, target, detail));
                }
                else if (_verifier == null)
                {
                    if (byteStartShifted)
                    {
                        _counts.Relocated++;
                        _counts.ContentUnverified++;
                        _entries.Add(BuildAssetEntry(
                            BuildDiffChangeKind.Relocated,
                            baseline,
                            target,
                            $"Relocated (ByteStart: {baseline.ByteStart:N0} -> {target.ByteStart:N0}; metadata unchanged, content not verified)",
                            contentVerified: false,
                            isRelocated: true));
                    }
                    else
                    {
                        _counts.Unchanged++;
                        _counts.ContentUnverified++;
                        _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Unchanged, baseline, target, "Metadata unchanged (content not verified)"));
                    }
                }
                else
                {
                    var fast = _verifier.TryCompareFast(baseline, target, _ct, out var reason);
                    if (fast == BuildDiffContentVerdict.Identical)
                    {
                        ApplyIdenticalResult(baseline, target, byteStartShifted);
                    }
                    else if (fast == BuildDiffContentVerdict.Unverified)
                    {
                        ApplyUnverifiedResult(baseline, target, byteStartShifted, reason);
                    }
                    else
                    {
                        _verifier.RequestObject(baseline.OriginalPath, baseline.SerializedFileName ?? string.Empty, baseline.PathId);
                        _verifier.RequestObject(target.OriginalPath, target.SerializedFileName ?? string.Empty, target.PathId);
                        _pendingChecks ??= new List<PendingContentCheck>();
                        _pendingChecks.Add(new PendingContentCheck(_entries.Count, baseline, target, IsMove: false, byteStartShifted));
                        _entries.Add(null!);
                    }
                }
            }

            public List<BuildDiffAssetEntry> Complete(out AssetDiffCounts counts)
            {
                if (_unmatchedBaseline.Count > 0 || _targetByFileAndPath.Count > 0)
                {
                    var unmatchedTargetByMoveKey = new Dictionary<(long PathId, ClassIDType Type, string Name), SnapshotBucket>(
                        _targetByFileAndPath.Count,
                        new TrimmedMoveKeyComparer());

                    foreach (var bucket in _targetByFileAndPath.Values)
                    {
                        EnqueueMoveTarget(unmatchedTargetByMoveKey, bucket.First);
                        if (bucket.Extra != null)
                        {
                            while (bucket.Extra.Count > 0)
                            {
                                EnqueueMoveTarget(unmatchedTargetByMoveKey, bucket.Extra.Dequeue());
                            }
                        }
                    }

                    _targetByFileAndPath.Clear();

                    for (var i = 0; i < _unmatchedBaseline.Count; i++)
                    {
                        if ((i & 0xFFF) == 0) _ct.ThrowIfCancellationRequested();
                        var b = _unmatchedBaseline[i];
                        var moveKey = (b.PathId, b.Type, b.Name ?? string.Empty);
                        if (unmatchedTargetByMoveKey.TryGetValue(moveKey, out var mq))
                        {
                            var t = mq.First;
                            if (mq.Extra is { Count: > 0 } extra)
                            {
                                mq.First = extra.Dequeue();
                                unmatchedTargetByMoveKey[moveKey] = mq;
                            }
                            else
                            {
                                unmatchedTargetByMoveKey.Remove(moveKey);
                            }

                            _counts.Moved++;
                            var extraChanges = DescribeAssetFieldChanges(b, t);
                            var moveDetail = $"Moved: {b.SerializedFileName} -> {t.SerializedFileName}";
                            if (extraChanges.Length > 0)
                            {
                                moveDetail = $"{moveDetail}; {extraChanges}";
                                _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Moved, b, t, moveDetail, contentVerified: false));
                            }
                            else if (_verifier != null)
                            {
                                var fast = _verifier.TryCompareFast(b, t, _ct, out var reason);
                                if (fast == BuildDiffContentVerdict.Identical)
                                {
                                    _counts.ContentVerified++;
                                    _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Moved, b, t, $"{moveDetail}; content identical", contentVerified: true));
                                }
                                else if (fast == BuildDiffContentVerdict.Unverified)
                                {
                                    _counts.ContentUnverified++;
                                    _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Moved, b, t, $"{moveDetail}; content not verified: {reason}", contentVerified: false));
                                }
                                else
                                {
                                    _verifier.RequestObject(b.OriginalPath, b.SerializedFileName ?? string.Empty, b.PathId);
                                    _verifier.RequestObject(t.OriginalPath, t.SerializedFileName ?? string.Empty, t.PathId);
                                    _pendingChecks ??= new List<PendingContentCheck>();
                                    _pendingChecks.Add(new PendingContentCheck(_entries.Count, b, t, IsMove: true, ByteStartShifted: false));
                                    _entries.Add(null!);
                                }
                            }
                            else
                            {
                                _counts.ContentUnverified++;
                                _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Moved, b, t, moveDetail, contentVerified: false));
                            }
                        }
                        else
                        {
                            _counts.Removed++;
                            _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Removed, b, target: null, $"Removed ({b.ByteSize:N0} B)"));
                        }
                    }

                    foreach (var mq in unmatchedTargetByMoveKey.Values)
                    {
                        _ct.ThrowIfCancellationRequested();
                        _counts.Added++;
                        _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Added, baseline: null, mq.First, $"Added (+{mq.First.ByteSize:N0} B)"));
                        if (mq.Extra != null)
                        {
                            while (mq.Extra.Count > 0)
                            {
                                _ct.ThrowIfCancellationRequested();
                                var extraTarget = mq.Extra.Dequeue();
                                _counts.Added++;
                                _entries.Add(BuildAssetEntry(BuildDiffChangeKind.Added, baseline: null, extraTarget, $"Added (+{extraTarget.ByteSize:N0} B)"));
                            }
                        }
                    }

                    unmatchedTargetByMoveKey.Clear();
                }

                if (_pendingChecks != null && _verifier != null)
                {
                    for (var i = 0; i < _pendingChecks.Count; i++)
                    {
                        _ct.ThrowIfCancellationRequested();
                        var p = _pendingChecks[i];
                        var verdict = _verifier.Compare(p.Baseline, p.Target, _ct, out var reason);
                        if (p.IsMove)
                        {
                            var moveDetail = $"Moved: {p.Baseline.SerializedFileName} -> {p.Target.SerializedFileName}";
                            var verified = verdict != BuildDiffContentVerdict.Unverified;
                            moveDetail += verdict switch
                            {
                                BuildDiffContentVerdict.Identical => "; content identical",
                                BuildDiffContentVerdict.Different => "; content changed",
                                _ => $"; content not verified: {reason}"
                            };
                            if (verified) _counts.ContentVerified++;
                            else _counts.ContentUnverified++;
                            _entries[p.EntryIndex] = BuildAssetEntry(BuildDiffChangeKind.Moved, p.Baseline, p.Target, moveDetail, verified);
                        }
                        else
                        {
                            _entries[p.EntryIndex] = verdict switch
                            {
                                BuildDiffContentVerdict.Identical => CreateIdenticalEntry(p.Baseline, p.Target, p.ByteStartShifted),
                                BuildDiffContentVerdict.Different => CreateDifferentEntry(p.Baseline, p.Target, p.ByteStartShifted),
                                _ => CreateUnverifiedEntry(p.Baseline, p.Target, p.ByteStartShifted, reason)
                            };
                        }
                    }

                    _pendingChecks.Clear();
                }

                _entries.Sort(static (a, b) =>
                {
                    var cmp = GetChangeSortRank(a.ChangeKind).CompareTo(GetChangeSortRank(b.ChangeKind));
                    if (cmp != 0) return cmp;
                    if (!ReferenceEquals(a.TypeName, b.TypeName))
                    {
                        cmp = string.Compare(a.TypeName, b.TypeName, StringComparison.OrdinalIgnoreCase);
                        if (cmp != 0) return cmp;
                    }
                    if (!ReferenceEquals(a.Name, b.Name))
                    {
                        cmp = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                        if (cmp != 0) return cmp;
                    }
                    return a.PathId.CompareTo(b.PathId);
                });

                counts = _counts;
                return _entries;
            }

            private void ApplyIdenticalResult(BuildDiffAssetSnapshot b, BuildDiffAssetSnapshot t, bool byteStartShifted)
            {
                _entries.Add(CreateIdenticalEntry(b, t, byteStartShifted));
            }

            private void ApplyUnverifiedResult(BuildDiffAssetSnapshot b, BuildDiffAssetSnapshot t, bool byteStartShifted, string reason)
            {
                _entries.Add(CreateUnverifiedEntry(b, t, byteStartShifted, reason));
            }

            private BuildDiffAssetEntry CreateIdenticalEntry(BuildDiffAssetSnapshot b, BuildDiffAssetSnapshot t, bool byteStartShifted)
            {
                _counts.ContentVerified++;
                if (byteStartShifted)
                {
                    _counts.Relocated++;
                    return BuildAssetEntry(
                        BuildDiffChangeKind.Relocated,
                        b,
                        t,
                        $"Relocated (ByteStart: {b.ByteStart:N0} -> {t.ByteStart:N0}; content identical)",
                        contentVerified: true,
                        isRelocated: true);
                }

                _counts.Unchanged++;
                return BuildAssetEntry(BuildDiffChangeKind.Unchanged, b, t, "Content identical", contentVerified: true);
            }

            private BuildDiffAssetEntry CreateDifferentEntry(BuildDiffAssetSnapshot b, BuildDiffAssetSnapshot t, bool byteStartShifted)
            {
                _counts.Modified++;
                _counts.ContentVerified++;
                var modifiedDetail = byteStartShifted
                    ? $"Content changed (ByteStart: {b.ByteStart:N0} -> {t.ByteStart:N0}; same name, type, size and container)"
                    : "Content changed (same name, type, size and container)";
                return BuildAssetEntry(BuildDiffChangeKind.Modified, b, t, modifiedDetail, contentVerified: true);
            }

            private BuildDiffAssetEntry CreateUnverifiedEntry(BuildDiffAssetSnapshot b, BuildDiffAssetSnapshot t, bool byteStartShifted, string reason)
            {
                _counts.ContentUnverified++;
                if (byteStartShifted)
                {
                    _counts.Relocated++;
                    return BuildAssetEntry(
                        BuildDiffChangeKind.Relocated,
                        b,
                        t,
                        $"Relocated (ByteStart: {b.ByteStart:N0} -> {t.ByteStart:N0}; content not verified: {reason})",
                        contentVerified: false,
                        isRelocated: true);
                }

                _counts.Unchanged++;
                return BuildAssetEntry(BuildDiffChangeKind.Unchanged, b, t, $"Metadata unchanged (content not verified: {reason})");
            }

            private static void EnqueueMoveTarget(
                Dictionary<(long PathId, ClassIDType Type, string Name), SnapshotBucket> map,
                BuildDiffAssetSnapshot snapshot)
            {
                var moveKey = (snapshot.PathId, snapshot.Type, snapshot.Name ?? string.Empty);
                if (!map.TryGetValue(moveKey, out var mq))
                {
                    map[moveKey] = new SnapshotBucket { First = snapshot };
                    return;
                }

                mq.Enqueue(snapshot);
                map[moveKey] = mq;
            }
        }

        private static BuildDiffAssetEntry BuildAssetEntry(
            BuildDiffChangeKind kind,
            BuildDiffAssetSnapshot? baseline,
            BuildDiffAssetSnapshot? target,
            string detail,
            bool contentVerified = false,
            bool isRelocated = false)
        {
            var effective = target ?? baseline!;
            var typeName = AssetItem.GetCachedTypeString(effective.Type);
            return new BuildDiffAssetEntry
            {
                ChangeKind = kind,
                AssetUniqueId = effective.AssetUniqueId,
                BaselineAssetUniqueId = baseline?.AssetUniqueId ?? string.Empty,
                TargetAssetUniqueId = target?.AssetUniqueId ?? string.Empty,
                PathId = effective.PathId,
                Name = string.IsNullOrWhiteSpace(effective.Name) ? $"{typeName} ({effective.PathId})" : effective.Name,
                BaselineName = baseline?.Name ?? string.Empty,
                TargetName = target?.Name ?? string.Empty,
                AssetType = effective.Type,
                TypeName = typeName,
                BaselineType = baseline?.Type ?? ClassIDType.UnknownType,
                TargetType = target?.Type ?? ClassIDType.UnknownType,
                SerializedFileName = effective.SerializedFileName,
                BaselineSerializedFileName = baseline?.SerializedFileName ?? string.Empty,
                TargetSerializedFileName = target?.SerializedFileName ?? string.Empty,
                BaselineOriginalPath = baseline?.OriginalPath ?? string.Empty,
                TargetOriginalPath = target?.OriginalPath ?? string.Empty,
                BaselineContainer = baseline?.Container ?? string.Empty,
                TargetContainer = target?.Container ?? string.Empty,
                BaselineByteSize = baseline?.ByteSize ?? 0,
                TargetByteSize = target?.ByteSize ?? 0,
                BaselineByteStart = baseline?.ByteStart ?? 0,
                TargetByteStart = target?.ByteStart ?? 0,
                IsRelocated = isRelocated,
                ContentVerified = contentVerified,
                Detail = detail
            };
        }

        private static string DescribeAssetFieldChanges(BuildDiffAssetSnapshot baseline, BuildDiffAssetSnapshot target)
        {
            List<string>? parts = null;
            if (baseline.ByteSize != target.ByteSize)
            {
                parts ??= new List<string>(4);
                parts.Add($"Size: {baseline.ByteSize:N0} -> {target.ByteSize:N0} ({FormatSignedBytes(target.ByteSize - baseline.ByteSize)})");
            }
            if (!string.Equals(baseline.Name, target.Name, StringComparison.Ordinal))
            {
                parts ??= new List<string>(4);
                parts.Add($"Name: '{baseline.Name}' -> '{target.Name}'");
            }
            if (baseline.Type != target.Type)
            {
                parts ??= new List<string>(4);
                parts.Add($"Type: {baseline.Type} -> {target.Type}");
            }
            if (!string.Equals(baseline.Container, target.Container, StringComparison.OrdinalIgnoreCase))
            {
                parts ??= new List<string>(4);
                parts.Add($"Container: '{baseline.Container}' -> '{target.Container}'");
            }

            return parts == null ? string.Empty : string.Join("; ", parts);
        }

        private static string GetDisplayRelativePath(string rootNorm, string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(rootNorm))
            {
                return filePath.Replace('\\', '/');
            }

            try
            {
                return Path.GetRelativePath(rootNorm, Path.GetFullPath(filePath)).Replace('\\', '/');
            }
            catch
            {
                return filePath.Replace('\\', '/');
            }
        }

        private static int GetChangeSortRank(BuildDiffChangeKind kind) => kind switch
        {
            BuildDiffChangeKind.Added => 0,
            BuildDiffChangeKind.Removed => 1,
            BuildDiffChangeKind.Modified => 2,
            BuildDiffChangeKind.Moved => 3,
            BuildDiffChangeKind.Relocated => 4,
            _ => 5
        };

        private static string FormatSignedBytes(long delta)
        {
            return delta >= 0 ? $"+{delta:N0} B" : $"{delta:N0} B";
        }

        private static void EnsureParentDirectory(string filePath)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        private static void WriteCsvRow11(
            StreamWriter writer,
            string f0, string f1, string f2, string f3, string f4,
            string f5, string f6, string f7, string f8, string f9, string f10)
        {
            WriteCsvField(writer, f0); writer.Write(',');
            WriteCsvField(writer, f1); writer.Write(',');
            WriteCsvField(writer, f2); writer.Write(',');
            WriteCsvField(writer, f3); writer.Write(',');
            WriteCsvField(writer, f4); writer.Write(',');
            WriteCsvField(writer, f5); writer.Write(',');
            WriteCsvField(writer, f6); writer.Write(',');
            WriteCsvField(writer, f7); writer.Write(',');
            WriteCsvField(writer, f8); writer.Write(',');
            WriteCsvField(writer, f9); writer.Write(',');
            WriteCsvField(writer, f10);
            writer.WriteLine();
        }

        private static void WriteCsvRow14(
            StreamWriter writer,
            string f0, string f1, string f2, string f3, string f4,
            string f5, string f6, string f7, string f8, string f9,
            string f10, string f11, IReadOnlyList<string> f12, string f13)
        {
            WriteCsvField(writer, f0); writer.Write(',');
            WriteCsvField(writer, f1); writer.Write(',');
            WriteCsvField(writer, f2); writer.Write(',');
            WriteCsvField(writer, f3); writer.Write(',');
            WriteCsvField(writer, f4); writer.Write(',');
            WriteCsvField(writer, f5); writer.Write(',');
            WriteCsvField(writer, f6); writer.Write(',');
            WriteCsvField(writer, f7); writer.Write(',');
            WriteCsvField(writer, f8); writer.Write(',');
            WriteCsvField(writer, f9); writer.Write(',');
            WriteCsvField(writer, f10); writer.Write(',');
            WriteCsvField(writer, f11); writer.Write(',');
            WriteCsvJoinedField(writer, f12); writer.Write(',');
            WriteCsvField(writer, f13);
            writer.WriteLine();
        }

        private static void WriteCsvJoinedField(StreamWriter writer, IReadOnlyList<string> values)
        {
            if (values.Count == 0)
            {
                return;
            }

            if (values.Count == 1)
            {
                WriteCsvField(writer, values[0]);
                return;
            }

            bool needsQuoting = false;
            for (var i = 0; i < values.Count; i++)
            {
                if (values[i] != null && values[i].AsSpan().IndexOfAny(CsvSpecialChars) >= 0)
                {
                    needsQuoting = true;
                    break;
                }
            }

            if (!needsQuoting)
            {
                for (var i = 0; i < values.Count; i++)
                {
                    if (i > 0) writer.Write(';');
                    writer.Write(values[i]);
                }
                return;
            }

            writer.Write('"');
            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0) writer.Write(';');
                WriteEscapedQuoteRun(writer, values[i] ?? string.Empty);
            }
            writer.Write('"');
        }

        private static void WriteCsvField(StreamWriter writer, string? value)
        {
            var text = value ?? string.Empty;
            if (text.AsSpan().IndexOfAny(CsvSpecialChars) < 0)
            {
                writer.Write(text);
                return;
            }

            writer.Write('"');
            WriteEscapedQuoteRun(writer, text);
            writer.Write('"');
        }

        private static void WriteEscapedQuoteRun(StreamWriter writer, string text)
        {
            var span = text.AsSpan();
            int quoteIdx;
            while ((quoteIdx = span.IndexOf('"')) >= 0)
            {
                if (quoteIdx > 0)
                {
                    writer.Write(span.Slice(0, quoteIdx));
                }

                writer.Write("\"\"");
                span = span.Slice(quoteIdx + 1);
            }

            if (!span.IsEmpty)
            {
                writer.Write(span);
            }
        }

        private static string EscapeMarkdownCell(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal);
        }

        private struct FileDiffCounts
        {
            public int Added;
            public int Removed;
            public int Modified;
            public int Unchanged;
        }

        private struct AssetDiffCounts
        {
            public int Added;
            public int Removed;
            public int Modified;
            public int Moved;
            public int Relocated;
            public int Unchanged;
            public int ContentVerified;
            public int ContentUnverified;
        }
    }
}
