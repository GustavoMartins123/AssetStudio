using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Analysis
{
    public enum SnapshotAssetChangeKind
    {
        UnchangedContentVerified = 0,
        UnchangedMetadataOnly = 1,
        Modified = 2,
        Added = 3,
        Removed = 4,
        Renamed = 5,
        Moved = 6,
        Repackaged = 7,
        Relocated = 8,
        CompressionOnly = 9,
        MetadataOnly = 10
    }

    public enum SnapshotFileChangeKind
    {
        Unchanged = 0,
        Added = 1,
        Removed = 2,
        Modified = 3,
        Repacked = 4,
        CompressionOnly = 5,
        MetadataOnly = 6
    }

    public enum SnapshotSemanticChangeKind
    {
        Unchanged = 0,
        Modified = 1,
        Added = 2,
        Removed = 3,
        Renamed = 4,
        Moved = 5,
        Relocated = 6,
        Repacked = 7,
        CompressionOnly = 8,
        MetadataOnly = 9
    }

    public enum SnapshotMatchConfidence
    {
        ExactIdentity = 0,
        ProvenContentHash = 1,
        StructuralFingerprintOnly = 2
    }

    public enum SnapshotFileComparisonConfidence
    {
        FilePresence,
        MetadataOnly,
        Sha256
    }

    public sealed class SnapshotFileDiffEntry
    {
        public string RelativePath { get; init; } = string.Empty;
        public SnapshotFileChangeKind ChangeKind { get; init; }
        public SnapshotSemanticChangeKind SemanticChangeKind { get; init; }
        public SnapshotFileComparisonConfidence Confidence { get; init; }
        public bool ContentVerified { get; init; }
        public PortableSnapshotFileEntry? BaselineFile { get; init; }
        public PortableSnapshotFileEntry? TargetFile { get; init; }
        public long SizeDelta => (TargetFile?.FileSize ?? 0L) - (BaselineFile?.FileSize ?? 0L);
        public IReadOnlyList<string> ChangedFields { get; init; } = Array.Empty<string>();
        public string Reason { get; init; } = string.Empty;
    }

    public sealed class SnapshotAssetDiffEntry
    {
        public SnapshotAssetChangeKind ChangeKind { get; init; }
        public SnapshotSemanticChangeKind SemanticChangeKind { get; init; }
        public SnapshotMatchConfidence Confidence { get; init; }
        public bool ContentVerified { get; init; }
        public PortableSnapshotAssetEntry? BaselineAsset { get; init; }
        public PortableSnapshotAssetEntry? TargetAsset { get; init; }
        public IReadOnlyList<string> ChangedFields { get; init; } = Array.Empty<string>();
        public string Reason { get; init; } = string.Empty;
    }

    public sealed class SnapshotBuildComparisonReport
    {
        public string BaselineSnapshotId { get; init; } = string.Empty;
        public string TargetSnapshotId { get; init; } = string.Empty;
        public string BaselineEngineVersion { get; init; } = string.Empty;
        public string TargetEngineVersion { get; init; } = string.Empty;
        public bool BaselineIncludesContentHashes { get; init; }
        public bool TargetIncludesContentHashes { get; init; }
        public string ContentScopeNote { get; init; } = string.Empty;
        public int ContentVerifiedAssetsCount { get; init; }
        public int ContentUnverifiedAssetsCount { get; init; }
        public int ContentVerifiedFilesCount { get; init; }
        public int ContentUnverifiedFilesCount { get; init; }

        public IReadOnlyList<SnapshotFileDiffEntry> FileDiffs { get; init; } = Array.Empty<SnapshotFileDiffEntry>();
        public IReadOnlyList<SnapshotAssetDiffEntry> AssetDiffs { get; init; } = Array.Empty<SnapshotAssetDiffEntry>();

        public int AddedFilesCount { get; init; }
        public int RemovedFilesCount { get; init; }
        public int ModifiedFilesCount { get; init; }
        public int UnchangedFilesCount { get; init; }
        public int RepackedFilesCount { get; init; }
        public int CompressionOnlyFilesCount { get; init; }
        public int MetadataOnlyFilesCount { get; init; }

        public int UnchangedContentVerifiedCount { get; init; }
        public int UnchangedMetadataOnlyCount { get; init; }
        public int UnchangedCount => UnchangedContentVerifiedCount + UnchangedMetadataOnlyCount;
        public int ModifiedCount { get; init; }
        public int AddedCount { get; init; }
        public int RemovedCount { get; init; }
        public int RenamedCount { get; init; }
        public int MovedCount { get; init; }
        public int RepackagedCount { get; init; }
        public int RelocatedCount { get; init; }
        public int RepackedCount { get; init; }
        public int CompressionOnlyCount { get; init; }
        public int MetadataOnlyCount { get; init; }

        public IReadOnlyDictionary<SnapshotAssetChangeKind, int> CountsByChangeKind { get; init; }
            = new Dictionary<SnapshotAssetChangeKind, int>();

        public IReadOnlyDictionary<SnapshotSemanticChangeKind, int> CountsBySemanticChangeKind { get; init; }
            = new Dictionary<SnapshotSemanticChangeKind, int>();

        public int GetCount(SnapshotAssetChangeKind kind)
        {
            return CountsByChangeKind.TryGetValue(kind, out var count) ? count : 0;
        }

        public int GetSemanticCount(SnapshotSemanticChangeKind kind)
        {
            return CountsBySemanticChangeKind.TryGetValue(kind, out var count) ? count : 0;
        }

        public string ToSummaryString()
        {
            var sb = new StringBuilder(512);
            sb.AppendLine("Snapshot Build Comparison Report");
            sb.AppendLine($"Engine: {(string.IsNullOrEmpty(BaselineEngineVersion) ? "(unknown)" : BaselineEngineVersion)} -> {(string.IsNullOrEmpty(TargetEngineVersion) ? "(unknown)" : TargetEngineVersion)}");
            sb.AppendLine($"Content hashes: baseline={BaselineIncludesContentHashes}, target={TargetIncludesContentHashes} (verified assets={ContentVerifiedAssetsCount}, unverified assets={ContentUnverifiedAssetsCount}, verified files={ContentVerifiedFilesCount}, unverified files={ContentUnverifiedFilesCount})");
            if (!string.IsNullOrWhiteSpace(ContentScopeNote))
            {
                sb.AppendLine($"Content scope: {ContentScopeNote}");
            }
            sb.AppendLine($"Files: +{AddedFilesCount} added, -{RemovedFilesCount} removed, ~{ModifiedFilesCount} modified, ={UnchangedFilesCount} unchanged (repacked={RepackedFilesCount}, compressionOnly={CompressionOnlyFilesCount}, metadataOnly={MetadataOnlyFilesCount})");
            sb.AppendLine("Assets:");
            sb.AppendLine($"  UnchangedContentVerified: {UnchangedContentVerifiedCount}");
            sb.AppendLine($"  UnchangedMetadataOnly: {UnchangedMetadataOnlyCount}");
            sb.AppendLine($"  Modified: {ModifiedCount}");
            sb.AppendLine($"  Added: {AddedCount}");
            sb.AppendLine($"  Removed: {RemovedCount}");
            sb.AppendLine($"  Renamed: {RenamedCount}");
            sb.AppendLine($"  Moved: {MovedCount}");
            sb.AppendLine($"  Repackaged: {RepackagedCount}");
            sb.AppendLine($"  Relocated: {RelocatedCount}");
            sb.AppendLine($"  Repacked: {RepackedCount}");
            sb.AppendLine($"  CompressionOnly: {CompressionOnlyCount}");
            sb.AppendLine($"  MetadataOnly: {MetadataOnlyCount}");
            return sb.ToString();
        }

        public string ToJson()
        {
            using var ms = new MemoryStream();
            WriteJson(ms, indented: true);
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        public void WriteJson(Stream stream, bool indented = true, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            const int flushThresholdBytes = 64 * 1024;
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented });
            writer.WriteStartObject();
            writer.WriteString("BaselineSnapshotId", BaselineSnapshotId);
            writer.WriteString("TargetSnapshotId", TargetSnapshotId);
            writer.WriteString("BaselineEngineVersion", BaselineEngineVersion);
            writer.WriteString("TargetEngineVersion", TargetEngineVersion);
            writer.WriteBoolean("BaselineIncludesContentHashes", BaselineIncludesContentHashes);
            writer.WriteBoolean("TargetIncludesContentHashes", TargetIncludesContentHashes);
            writer.WriteString("ContentScopeNote", ContentScopeNote);
            writer.WriteNumber("ContentVerifiedAssetsCount", ContentVerifiedAssetsCount);
            writer.WriteNumber("ContentUnverifiedAssetsCount", ContentUnverifiedAssetsCount);
            writer.WriteNumber("ContentVerifiedFilesCount", ContentVerifiedFilesCount);
            writer.WriteNumber("ContentUnverifiedFilesCount", ContentUnverifiedFilesCount);

            writer.WritePropertyName("FileDiffs");
            writer.WriteStartArray();
            for (int i = 0; i < FileDiffs.Count; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (writer.BytesPending >= flushThresholdBytes)
                    {
                        writer.Flush();
                    }
                }

                var f = FileDiffs[i];
                writer.WriteStartObject();
                writer.WriteString("RelativePath", f.RelativePath);
                writer.WriteString("ChangeKind", f.ChangeKind.ToString());
                writer.WriteString("SemanticChangeKind", f.SemanticChangeKind.ToString());
                writer.WriteString("Confidence", f.Confidence.ToString());
                writer.WriteBoolean("ContentVerified", f.ContentVerified);
                writer.WritePropertyName("BaselineFile");
                if (f.BaselineFile != null)
                {
                    PortableBuildSnapshotBuilder.WriteFileEntryJson(writer, f.BaselineFile);
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WritePropertyName("TargetFile");
                if (f.TargetFile != null)
                {
                    PortableBuildSnapshotBuilder.WriteFileEntryJson(writer, f.TargetFile);
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WriteNumber("SizeDelta", f.SizeDelta);
                writer.WritePropertyName("ChangedFields");
                writer.WriteStartArray();
                for (int c = 0; c < f.ChangedFields.Count; c++)
                {
                    writer.WriteStringValue(f.ChangedFields[c]);
                }
                writer.WriteEndArray();
                writer.WriteString("Reason", f.Reason);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("AssetDiffs");
            writer.WriteStartArray();
            for (int i = 0; i < AssetDiffs.Count; i++)
            {
                if ((i & 0xFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (writer.BytesPending >= flushThresholdBytes)
                    {
                        writer.Flush();
                    }
                }

                var a = AssetDiffs[i];
                writer.WriteStartObject();
                writer.WriteString("ChangeKind", a.ChangeKind.ToString());
                writer.WriteString("SemanticChangeKind", a.SemanticChangeKind.ToString());
                writer.WriteString("Confidence", a.Confidence.ToString());
                writer.WriteBoolean("ContentVerified", a.ContentVerified);
                writer.WritePropertyName("BaselineAsset");
                if (a.BaselineAsset != null)
                {
                    PortableBuildSnapshotBuilder.WriteAssetEntryJson(writer, a.BaselineAsset);
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WritePropertyName("TargetAsset");
                if (a.TargetAsset != null)
                {
                    PortableBuildSnapshotBuilder.WriteAssetEntryJson(writer, a.TargetAsset);
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WritePropertyName("ChangedFields");
                writer.WriteStartArray();
                for (int c = 0; c < a.ChangedFields.Count; c++)
                {
                    writer.WriteStringValue(a.ChangedFields[c]);
                }
                writer.WriteEndArray();
                writer.WriteString("Reason", a.Reason);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteNumber("AddedFilesCount", AddedFilesCount);
            writer.WriteNumber("RemovedFilesCount", RemovedFilesCount);
            writer.WriteNumber("ModifiedFilesCount", ModifiedFilesCount);
            writer.WriteNumber("UnchangedFilesCount", UnchangedFilesCount);
            writer.WriteNumber("RepackedFilesCount", RepackedFilesCount);
            writer.WriteNumber("CompressionOnlyFilesCount", CompressionOnlyFilesCount);
            writer.WriteNumber("MetadataOnlyFilesCount", MetadataOnlyFilesCount);

            writer.WriteNumber("UnchangedContentVerifiedCount", UnchangedContentVerifiedCount);
            writer.WriteNumber("UnchangedMetadataOnlyCount", UnchangedMetadataOnlyCount);
            writer.WriteNumber("UnchangedCount", UnchangedCount);
            writer.WriteNumber("ModifiedCount", ModifiedCount);
            writer.WriteNumber("AddedCount", AddedCount);
            writer.WriteNumber("RemovedCount", RemovedCount);
            writer.WriteNumber("RenamedCount", RenamedCount);
            writer.WriteNumber("MovedCount", MovedCount);
            writer.WriteNumber("RepackagedCount", RepackagedCount);
            writer.WriteNumber("RelocatedCount", RelocatedCount);
            writer.WriteNumber("RepackedCount", RepackedCount);
            writer.WriteNumber("CompressionOnlyCount", CompressionOnlyCount);
            writer.WriteNumber("MetadataOnlyCount", MetadataOnlyCount);

            writer.WritePropertyName("CountsByChangeKind");
            writer.WriteStartObject();
            foreach (var kvp in CountsByChangeKind)
            {
                writer.WriteNumber(kvp.Key.ToString(), kvp.Value);
            }
            writer.WriteEndObject();

            writer.WritePropertyName("CountsBySemanticChangeKind");
            writer.WriteStartObject();
            foreach (var kvp in CountsBySemanticChangeKind)
            {
                writer.WriteNumber(kvp.Key.ToString(), kvp.Value);
            }
            writer.WriteEndObject();

            writer.WriteEndObject();
            writer.Flush();
        }

        public void ExportJson(string outputPath, bool indented = true, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(outputPath));
            }

            var fullPath = Path.GetFullPath(outputPath);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
            WriteJson(stream, indented, cancellationToken);
        }
    }

    public sealed class SnapshotComparisonOptions
    {
        public bool IncludeUnchanged { get; set; } = true;
        public Action<SnapshotAssetDiffEntry>? OnAssetDiff { get; set; }
    }

    public static class SnapshotBuildComparator
    {
        internal static SnapshotBuildComparisonReport CompareInputs(
            string baselinePath,
            string targetPath,
            PortableSnapshotOptions options,
            CancellationToken cancellationToken,
            Func<string, AssetsManager>? createSingleFileManager = null)
        {
            var baseline = ReadInput(baselinePath, options, createSingleFileManager, cancellationToken);
            var target = ReadInput(targetPath, options, createSingleFileManager, cancellationToken);
            return Compare(baseline, target, cancellationToken);
        }

        private static PortableBuildSnapshot ReadInput(
            string path,
            PortableSnapshotOptions options,
            Func<string, AssetsManager>? createSingleFileManager,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(path))
            {
                return PortableBuildSnapshotBuilder.CreateFromDirectory(path, options, cancellationToken);
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Build or snapshot was not found: '{path}'.", path);
            }

            if (LooksLikeJsonFile(path))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return PortableBuildSnapshot.ReadJsonFile(path, cancellationToken);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException($"Could not read snapshot '{path}': {ex.Message}", ex);
                }
            }

            return PortableBuildSnapshotBuilder.CreateFromFile(path, options, createSingleFileManager, cancellationToken);
        }

        private static bool LooksLikeJsonFile(string filePath)
        {
            if (string.Equals(Path.GetExtension(filePath), ".json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> probe = stackalloc byte[64];
            int read = stream.ReadAtLeast(probe, probe.Length, false);
            int start = read >= 3 && probe[0] == 0xEF && probe[1] == 0xBB && probe[2] == 0xBF ? 3 : 0;
            while (start < read && probe[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                start++;
            }

            return start < read && probe[start] == (byte)'{';
        }

        public static SnapshotBuildComparisonReport Compare(
            PortableBuildSnapshot baseline,
            PortableBuildSnapshot target,
            CancellationToken cancellationToken = default)
        {
            return Compare(baseline, target, options: null, cancellationToken);
        }

        public static SnapshotBuildComparisonReport Compare(
            PortableBuildSnapshot baseline,
            PortableBuildSnapshot target,
            SnapshotComparisonOptions? options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);

            PortableBuildSnapshotBuilder.EnsureValid(baseline, cancellationToken);
            PortableBuildSnapshotBuilder.EnsureValid(target, cancellationToken);

            bool includeUnchanged = options?.IncludeUnchanged ?? true;
            var onAssetDiff = options?.OnAssetDiff;

            var baselineFilesByPath = new Dictionary<string, PortableSnapshotFileEntry>(baseline.Files.Count, StringComparer.Ordinal);
            for (int i = 0; i < baseline.Files.Count; i++)
            {
                var f = baseline.Files[i];
                baselineFilesByPath[f.RelativePath] = f;
            }

            var targetFilesByPath = new Dictionary<string, PortableSnapshotFileEntry>(target.Files.Count, StringComparer.Ordinal);
            for (int i = 0; i < target.Files.Count; i++)
            {
                var f = target.Files[i];
                targetFilesByPath[f.RelativePath] = f;
            }

            var assetDiffs = CompareAssets(
                baseline,
                target,
                baselineFilesByPath,
                targetFilesByPath,
                includeUnchanged,
                cancellationToken,
                out var fileAssetStats,
                out var countsByKind,
                out var countsBySemantic,
                out int verifiedAssetsCount,
                out int unverifiedAssetsCount);

            var fileDiffs = CompareFiles(
                baselineFilesByPath,
                targetFilesByPath,
                fileAssetStats,
                cancellationToken,
                out var fileCounts,
                out var filesWithContentOrMembershipChanges);

            RefineAssetDiffsWithFileContext(
                assetDiffs,
                baselineFilesByPath,
                targetFilesByPath,
                filesWithContentOrMembershipChanges,
                cancellationToken);

            for (int i = 0; i < assetDiffs.Count; i++)
            {
                if ((i & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var entry = assetDiffs[i];
                countsByKind[entry.ChangeKind]++;
                countsBySemantic[entry.SemanticChangeKind]++;
                if (entry.BaselineAsset != null && entry.TargetAsset != null)
                {
                    if (entry.ContentVerified)
                    {
                        verifiedAssetsCount++;
                    }
                    else
                    {
                        unverifiedAssetsCount++;
                    }
                }

                onAssetDiff?.Invoke(entry);
            }

            int verifiedFilesCount = 0;
            int unverifiedFilesCount = 0;
            for (int i = 0; i < fileDiffs.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = fileDiffs[i];
                if (entry.BaselineFile != null && entry.TargetFile != null)
                {
                    if (entry.ContentVerified)
                    {
                        verifiedFilesCount++;
                    }
                    else
                    {
                        unverifiedFilesCount++;
                    }
                }
            }

            var contentScopeNote = BuildContentScopeNote(
                baseline.IncludesContentHashes,
                target.IncludesContentHashes,
                verifiedAssetsCount,
                unverifiedAssetsCount,
                verifiedFilesCount,
                unverifiedFilesCount);

            return new SnapshotBuildComparisonReport
            {
                BaselineSnapshotId = baseline.SnapshotId,
                TargetSnapshotId = target.SnapshotId,
                BaselineEngineVersion = baseline.EngineVersion,
                TargetEngineVersion = target.EngineVersion,
                BaselineIncludesContentHashes = baseline.IncludesContentHashes,
                TargetIncludesContentHashes = target.IncludesContentHashes,
                ContentScopeNote = contentScopeNote,
                ContentVerifiedAssetsCount = verifiedAssetsCount,
                ContentUnverifiedAssetsCount = unverifiedAssetsCount,
                ContentVerifiedFilesCount = verifiedFilesCount,
                ContentUnverifiedFilesCount = unverifiedFilesCount,
                FileDiffs = fileDiffs,
                AssetDiffs = assetDiffs,
                AddedFilesCount = fileCounts.Added,
                RemovedFilesCount = fileCounts.Removed,
                ModifiedFilesCount = fileCounts.Modified,
                UnchangedFilesCount = fileCounts.Unchanged,
                RepackedFilesCount = fileCounts.Repacked,
                CompressionOnlyFilesCount = fileCounts.CompressionOnly,
                MetadataOnlyFilesCount = fileCounts.MetadataOnly,
                UnchangedContentVerifiedCount = countsByKind[SnapshotAssetChangeKind.UnchangedContentVerified],
                UnchangedMetadataOnlyCount = countsByKind[SnapshotAssetChangeKind.UnchangedMetadataOnly],
                ModifiedCount = countsByKind[SnapshotAssetChangeKind.Modified],
                AddedCount = countsByKind[SnapshotAssetChangeKind.Added],
                RemovedCount = countsByKind[SnapshotAssetChangeKind.Removed],
                RenamedCount = countsByKind[SnapshotAssetChangeKind.Renamed],
                MovedCount = countsByKind[SnapshotAssetChangeKind.Moved],
                RepackagedCount = countsByKind[SnapshotAssetChangeKind.Repackaged],
                RelocatedCount = countsBySemantic[SnapshotSemanticChangeKind.Relocated],
                RepackedCount = countsBySemantic[SnapshotSemanticChangeKind.Repacked],
                CompressionOnlyCount = countsBySemantic[SnapshotSemanticChangeKind.CompressionOnly],
                MetadataOnlyCount = countsBySemantic[SnapshotSemanticChangeKind.MetadataOnly],
                CountsByChangeKind = countsByKind,
                CountsBySemanticChangeKind = countsBySemantic
            };
        }

        private static string BuildContentScopeNote(
            bool baselineIncludesContentHashes,
            bool targetIncludesContentHashes,
            int verifiedAssetsCount,
            int unverifiedAssetsCount,
            int verifiedFilesCount,
            int unverifiedFilesCount)
        {
            if (verifiedAssetsCount == 0 && unverifiedAssetsCount == 0 && verifiedFilesCount == 0 && unverifiedFilesCount == 0)
            {
                return baselineIncludesContentHashes && targetIncludesContentHashes
                    ? "Content verified: both snapshots include SHA-256 content hashes (no matched files or assets required byte comparison)."
                    : "Content not verified: metadata-only snapshot comparison (identical metadata does not prove identical binary content).";
            }

            if (baselineIncludesContentHashes && targetIncludesContentHashes && unverifiedAssetsCount == 0 && unverifiedFilesCount == 0)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"Content verified: {verifiedAssetsCount:N0} matched asset(s) across all serialized Unity classes (including MonoBehaviour, Material, Shader, Sprite, AnimationClip, Font, TextAsset) and .resS/.resource streamed ranges, plus {verifiedFilesCount:N0} matched file(s), were compared using SHA-256 content hashes.");
            }

            if (verifiedAssetsCount > 0 || verifiedFilesCount > 0)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"Partial content verification: {verifiedAssetsCount:N0} matched asset(s) and {verifiedFilesCount:N0} matched file(s) were verified by SHA-256 content hash; {unverifiedAssetsCount:N0} matched asset(s) and {unverifiedFilesCount:N0} matched file(s) were compared by metadata/structure only (identical metadata does not prove identical binary content).");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Content not verified: metadata-only comparison ({unverifiedAssetsCount:N0} matched asset(s) and {unverifiedFilesCount:N0} matched file(s) compared without SHA-256 content hashes; identical metadata does not prove identical binary content).");
        }

        private static List<SnapshotFileDiffEntry> CompareFiles(
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles,
            Dictionary<string, FileAssetDiffSummary> fileAssetStats,
            CancellationToken cancellationToken,
            out FileCounts counts,
            out HashSet<string> filesWithContentOrMembershipChanges)
        {
            counts = default;
            filesWithContentOrMembershipChanges = new HashSet<string>(StringComparer.Ordinal);
            var diffs = new List<SnapshotFileDiffEntry>(baselineFiles.Count + targetFiles.Count);

            foreach (var (path, bFile) in baselineFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!targetFiles.TryGetValue(path, out var tFile))
                {
                    counts.Removed++;
                    diffs.Add(new SnapshotFileDiffEntry
                    {
                        RelativePath = path,
                        ChangeKind = SnapshotFileChangeKind.Removed,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Removed,
                        Confidence = SnapshotFileComparisonConfidence.FilePresence,
                        BaselineFile = bFile,
                        TargetFile = null,
                        ChangedFields = new[] { "Removed" },
                        Reason = $"File removed ({bFile.FileSize.ToString("N0", CultureInfo.InvariantCulture)} B)"
                    });
                    continue;
                }

                bool hasBothHashes = !string.IsNullOrEmpty(bFile.FileSha256) && !string.IsNullOrEmpty(tFile.FileSha256);
                var confidence = hasBothHashes
                    ? SnapshotFileComparisonConfidence.Sha256
                    : SnapshotFileComparisonConfidence.MetadataOnly;
                var changed = new List<string>(9);
                if (bFile.FileSize != tFile.FileSize) changed.Add("FileSize");
                if (hasBothHashes && !string.Equals(bFile.FileSha256, tFile.FileSha256, StringComparison.Ordinal)) changed.Add("FileSha256");
                if (!string.Equals(bFile.UnityVersion, tFile.UnityVersion, StringComparison.Ordinal)) changed.Add("UnityVersion");
                if (bFile.FormatVersion != tFile.FormatVersion) changed.Add("FormatVersion");
                if (bFile.BundleFormatVersion.HasValue && tFile.BundleFormatVersion.HasValue
                    && bFile.BundleFormatVersion.Value != tFile.BundleFormatVersion.Value)
                {
                    changed.Add("BundleFormatVersion");
                }
                if (!string.Equals(bFile.ContainerKind, tFile.ContainerKind, StringComparison.Ordinal)) changed.Add("ContainerKind");
                if (bFile.ObjectCount != tFile.ObjectCount) changed.Add("ObjectCount");
                if (bFile.HasTypeTrees.HasValue && tFile.HasTypeTrees.HasValue && bFile.HasTypeTrees != tFile.HasTypeTrees) changed.Add("HasTypeTrees");
                if (!string.IsNullOrEmpty(bFile.CompressionKind) && !string.IsNullOrEmpty(tFile.CompressionKind)
                    && !string.Equals(bFile.CompressionKind, tFile.CompressionKind, StringComparison.OrdinalIgnoreCase))
                {
                    changed.Add("CompressionKind");
                }

                fileAssetStats.TryGetValue(path, out var stats);
                bool hasAssetContentChanges = stats.HasContentOrMembershipChanges
                    || stats.HasUnverifiedAssets
                    || stats.MatchedCount == 0
                    || bFile.ObjectCount != tFile.ObjectCount;
                if (hasAssetContentChanges)
                {
                    filesWithContentOrMembershipChanges.Add(path);
                }

                if (changed.Count > 0)
                {
                    if (hasAssetContentChanges)
                    {
                        counts.Modified++;
                        diffs.Add(new SnapshotFileDiffEntry
                        {
                            RelativePath = path,
                            ChangeKind = SnapshotFileChangeKind.Modified,
                            SemanticChangeKind = SnapshotSemanticChangeKind.Modified,
                            Confidence = confidence,
                            ContentVerified = hasBothHashes,
                            BaselineFile = bFile,
                            TargetFile = tFile,
                            ChangedFields = changed,
                            Reason = "Modified fields: " + string.Join(", ", changed)
                        });
                    }
                    else
                    {
                        bool compressionChanged = changed.Contains("CompressionKind");
                        bool containerChanged = changed.Contains("ContainerKind");
                        var metaFields = changed.Where(IsFileMetadataField).ToList();
                        bool metaChanged = metaFields.Count > 0;

                        if (compressionChanged && !containerChanged && !metaChanged && !stats.HasRelocatedAssets)
                        {
                            counts.CompressionOnly++;
                            diffs.Add(new SnapshotFileDiffEntry
                            {
                                RelativePath = path,
                                ChangeKind = SnapshotFileChangeKind.CompressionOnly,
                                SemanticChangeKind = SnapshotSemanticChangeKind.CompressionOnly,
                                Confidence = confidence,
                                ContentVerified = hasBothHashes,
                                BaselineFile = bFile,
                                TargetFile = tFile,
                                ChangedFields = changed,
                                Reason = $"Compression changed only ({bFile.CompressionKind} -> {tFile.CompressionKind}); uncompressed asset payloads identical"
                            });
                        }
                        else if (metaChanged && !compressionChanged && !containerChanged)
                        {
                            counts.MetadataOnly++;
                            diffs.Add(new SnapshotFileDiffEntry
                            {
                                RelativePath = path,
                                ChangeKind = SnapshotFileChangeKind.MetadataOnly,
                                SemanticChangeKind = SnapshotSemanticChangeKind.MetadataOnly,
                                Confidence = confidence,
                                ContentVerified = hasBothHashes,
                                BaselineFile = bFile,
                                TargetFile = tFile,
                                ChangedFields = changed,
                                Reason = "Metadata changed only (" + string.Join(", ", metaFields) + "); asset payloads and compression identical"
                            });
                        }
                        else
                        {
                            counts.Repacked++;
                            diffs.Add(new SnapshotFileDiffEntry
                            {
                                RelativePath = path,
                                ChangeKind = SnapshotFileChangeKind.Repacked,
                                SemanticChangeKind = SnapshotSemanticChangeKind.Repacked,
                                Confidence = confidence,
                                ContentVerified = hasBothHashes,
                                BaselineFile = bFile,
                                TargetFile = tFile,
                                ChangedFields = changed,
                                Reason = "Container repacked with identical asset payloads (" + string.Join(", ", changed) + ")"
                            });
                        }
                    }
                }
                else
                {
                    counts.Unchanged++;
                    diffs.Add(new SnapshotFileDiffEntry
                    {
                        RelativePath = path,
                        ChangeKind = SnapshotFileChangeKind.Unchanged,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Unchanged,
                        Confidence = confidence,
                        ContentVerified = hasBothHashes,
                        BaselineFile = bFile,
                        TargetFile = tFile,
                        ChangedFields = Array.Empty<string>(),
                        Reason = hasBothHashes
                            ? "File SHA-256 identical"
                            : "Available file metadata unchanged (file content not verified)"
                    });
                }
            }

            foreach (var (path, tFile) in targetFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (baselineFiles.ContainsKey(path))
                {
                    continue;
                }

                counts.Added++;
                diffs.Add(new SnapshotFileDiffEntry
                {
                    RelativePath = path,
                    ChangeKind = SnapshotFileChangeKind.Added,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Added,
                    Confidence = SnapshotFileComparisonConfidence.FilePresence,
                    BaselineFile = null,
                    TargetFile = tFile,
                    ChangedFields = new[] { "Added" },
                    Reason = $"File added (+{tFile.FileSize.ToString("N0", CultureInfo.InvariantCulture)} B)"
                });
            }

            diffs.Sort(static (a, b) =>
            {
                int cmp = GetFileSortRank(a.ChangeKind).CompareTo(GetFileSortRank(b.ChangeKind));
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.RelativePath, b.RelativePath);
            });

            return diffs;
        }

        private static void RefineAssetDiffsWithFileContext(
            List<SnapshotAssetDiffEntry> assetDiffs,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles,
            HashSet<string> filesWithContentOrMembershipChanges,
            CancellationToken cancellationToken)
        {
            if (filesWithContentOrMembershipChanges.Count == 0)
            {
                return;
            }

            bool needsSort = false;
            for (int i = 0; i < assetDiffs.Count; i++)
            {
                if ((i & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var entry = assetDiffs[i];
                if (entry.BaselineAsset == null || entry.TargetAsset == null)
                {
                    continue;
                }

                var path = entry.TargetAsset.RelativeFilePath;
                if (!string.Equals(entry.BaselineAsset.RelativeFilePath, path, StringComparison.Ordinal)
                    || !filesWithContentOrMembershipChanges.Contains(path))
                {
                    continue;
                }

                if (entry.SemanticChangeKind == SnapshotSemanticChangeKind.CompressionOnly)
                {
                    assetDiffs[i] = new SnapshotAssetDiffEntry
                    {
                        ChangeKind = entry.ChangeKind,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Repacked,
                        Confidence = entry.Confidence,
                        ContentVerified = entry.ContentVerified,
                        BaselineAsset = entry.BaselineAsset,
                        TargetAsset = entry.TargetAsset,
                        ChangedFields = entry.ChangedFields,
                        Reason = $"Identical content hash across repacked container ({string.Join(", ", entry.ChangedFields)})"
                    };
                }
                else if (entry.ChangeKind == SnapshotAssetChangeKind.MetadataOnly)
                {
                    bool isBundle = baselineFiles.TryGetValue(path, out var bFile)
                        && targetFiles.TryGetValue(path, out var tFile)
                        && IsBundleContainerKind(bFile.ContainerKind)
                        && IsBundleContainerKind(tFile.ContainerKind);
                    bool isRelocated = IsRelocatedPair(entry.BaselineAsset, entry.TargetAsset);

                    SnapshotAssetDiffEntry? updated = null;
                    if (isBundle)
                    {
                        updated = new SnapshotAssetDiffEntry
                        {
                            ChangeKind = SnapshotAssetChangeKind.Repackaged,
                            SemanticChangeKind = isRelocated ? SnapshotSemanticChangeKind.Relocated : SnapshotSemanticChangeKind.Repacked,
                            Confidence = entry.Confidence,
                            ContentVerified = entry.ContentVerified,
                            BaselineAsset = entry.BaselineAsset,
                            TargetAsset = entry.TargetAsset,
                            ChangedFields = entry.ChangedFields,
                            Reason = isRelocated
                                ? $"Relocated across repacked container ({string.Join(", ", entry.ChangedFields)})"
                                : $"Identical content hash across repacked container ({string.Join(", ", entry.ChangedFields)})"
                        };
                    }
                    else if (isRelocated)
                    {
                        updated = new SnapshotAssetDiffEntry
                        {
                            ChangeKind = SnapshotAssetChangeKind.Relocated,
                            SemanticChangeKind = SnapshotSemanticChangeKind.Relocated,
                            Confidence = entry.Confidence,
                            ContentVerified = entry.ContentVerified,
                            BaselineAsset = entry.BaselineAsset,
                            TargetAsset = entry.TargetAsset,
                            ChangedFields = entry.ChangedFields,
                            Reason = BuildRelocationReason(entry.BaselineAsset, entry.TargetAsset, viaExternalSemanticHash: false)
                        };
                    }

                    if (updated != null)
                    {
                        if (!needsSort && GetAssetSortRank(updated.ChangeKind) != GetAssetSortRank(entry.ChangeKind))
                        {
                            if ((i > 0 && CompareAssetDiffEntries(assetDiffs[i - 1], updated) > 0)
                                || (i + 1 < assetDiffs.Count && CompareAssetDiffEntries(updated, assetDiffs[i + 1]) > 0))
                            {
                                needsSort = true;
                            }
                        }

                        assetDiffs[i] = updated;
                    }
                }
            }

            if (needsSort)
            {
                assetDiffs.Sort(CompareAssetDiffEntries);
            }
        }

        private struct IndexList
        {
            public int First;
            public List<int>? Rest;

            public int Count => 1 + (Rest?.Count ?? 0);

            public int this[int index] => index == 0 ? First : Rest![index - 1];

            public void Add(int value)
            {
                Rest ??= new List<int>(2);
                Rest.Add(value);
            }
        }

        private static List<SnapshotAssetDiffEntry> CompareAssets(
            PortableBuildSnapshot baseline,
            PortableBuildSnapshot target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles,
            bool includeUnchanged,
            CancellationToken cancellationToken,
            out Dictionary<string, FileAssetDiffSummary> fileAssetStats,
            out Dictionary<SnapshotAssetChangeKind, int> countsByKind,
            out Dictionary<SnapshotSemanticChangeKind, int> countsBySemantic,
            out int verifiedAssetsCount,
            out int unverifiedAssetsCount)
        {
            var baselineAssets = baseline.Assets;
            var targetAssets = target.Assets;
            var baselineMatched = new bool[baselineAssets.Count];
            var targetMatched = new bool[targetAssets.Count];
            var results = includeUnchanged
                ? new List<SnapshotAssetDiffEntry>(Math.Max(baselineAssets.Count, targetAssets.Count))
                : new List<SnapshotAssetDiffEntry>();

            fileAssetStats = new Dictionary<string, FileAssetDiffSummary>(Math.Max(baselineFiles.Count, targetFiles.Count), StringComparer.Ordinal);
            countsByKind = new Dictionary<SnapshotAssetChangeKind, int>
            {
                [SnapshotAssetChangeKind.UnchangedContentVerified] = 0,
                [SnapshotAssetChangeKind.UnchangedMetadataOnly] = 0,
                [SnapshotAssetChangeKind.Modified] = 0,
                [SnapshotAssetChangeKind.Added] = 0,
                [SnapshotAssetChangeKind.Removed] = 0,
                [SnapshotAssetChangeKind.Renamed] = 0,
                [SnapshotAssetChangeKind.Moved] = 0,
                [SnapshotAssetChangeKind.Repackaged] = 0,
                [SnapshotAssetChangeKind.Relocated] = 0,
                [SnapshotAssetChangeKind.CompressionOnly] = 0,
                [SnapshotAssetChangeKind.MetadataOnly] = 0
            };
            countsBySemantic = new Dictionary<SnapshotSemanticChangeKind, int>
            {
                [SnapshotSemanticChangeKind.Unchanged] = 0,
                [SnapshotSemanticChangeKind.Modified] = 0,
                [SnapshotSemanticChangeKind.Added] = 0,
                [SnapshotSemanticChangeKind.Removed] = 0,
                [SnapshotSemanticChangeKind.Renamed] = 0,
                [SnapshotSemanticChangeKind.Moved] = 0,
                [SnapshotSemanticChangeKind.Relocated] = 0,
                [SnapshotSemanticChangeKind.Repacked] = 0,
                [SnapshotSemanticChangeKind.CompressionOnly] = 0,
                [SnapshotSemanticChangeKind.MetadataOnly] = 0
            };
            int skippedVerifiedAssets = 0;
            int skippedUnverifiedAssets = 0;
            int skippedUnchangedVerified = 0;
            int skippedUnchangedMetadata = 0;

            void RecordEntry(
                SnapshotAssetDiffEntry entry,
                Dictionary<string, FileAssetDiffSummary> stats)
            {
                string? bPath = entry.BaselineAsset?.RelativeFilePath;
                string? tPath = entry.TargetAsset?.RelativeFilePath;
                bool isContentOrMembershipChange = entry.ChangeKind is SnapshotAssetChangeKind.Added
                    or SnapshotAssetChangeKind.Removed
                    or SnapshotAssetChangeKind.Modified
                    or SnapshotAssetChangeKind.Renamed
                    or SnapshotAssetChangeKind.Moved;
                bool isRelocated = entry.BaselineAsset != null && entry.TargetAsset != null
                    && IsRelocatedPair(entry.BaselineAsset, entry.TargetAsset);

                if (!string.IsNullOrEmpty(bPath) && string.Equals(bPath, tPath, StringComparison.Ordinal))
                {
                    stats.TryGetValue(bPath, out var summary);
                    summary.MatchedCount++;
                    if (isContentOrMembershipChange) summary.HasContentOrMembershipChanges = true;
                    if (!entry.ContentVerified) summary.HasUnverifiedAssets = true;
                    if (isRelocated) summary.HasRelocatedAssets = true;
                    stats[bPath] = summary;
                }
                else
                {
                    if (!string.IsNullOrEmpty(bPath))
                    {
                        stats.TryGetValue(bPath, out var bSummary);
                        bSummary.HasContentOrMembershipChanges = true;
                        stats[bPath] = bSummary;
                    }
                    if (!string.IsNullOrEmpty(tPath))
                    {
                        stats.TryGetValue(tPath, out var tSummary);
                        tSummary.HasContentOrMembershipChanges = true;
                        stats[tPath] = tSummary;
                    }
                }

                if (!includeUnchanged && entry.ChangeKind is SnapshotAssetChangeKind.UnchangedContentVerified or SnapshotAssetChangeKind.UnchangedMetadataOnly)
                {
                    if (entry.ChangeKind == SnapshotAssetChangeKind.UnchangedContentVerified)
                    {
                        skippedUnchangedVerified++;
                    }
                    else
                    {
                        skippedUnchangedMetadata++;
                    }

                    if (entry.BaselineAsset != null && entry.TargetAsset != null)
                    {
                        if (entry.ContentVerified) skippedVerifiedAssets++;
                        else skippedUnverifiedAssets++;
                    }

                    return;
                }

                results.Add(entry);
            }

            var identicalFiles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var bFile in baselineFiles.Values)
            {
                if (!string.IsNullOrEmpty(bFile.FileSha256)
                    && targetFiles.TryGetValue(bFile.RelativePath, out var tFile)
                    && string.Equals(bFile.FileSha256, tFile.FileSha256, StringComparison.Ordinal))
                {
                    identicalFiles.Add(bFile.RelativePath);
                }
            }

            // Exact stable key (RelativeFilePath, SerializedFileName, PathId, Type).
            var targetByFullKey = new Dictionary<(string RelativeFilePath, string SerializedFileName, long PathId, ClassIDType Type), int>(targetAssets.Count);
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if ((ti & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
                var t = targetAssets[ti];
                targetByFullKey.Add((t.RelativeFilePath, t.SerializedFileName ?? string.Empty, t.PathId, t.Type), ti);
            }

            int unmatchedBaseCount = baselineAssets.Count;
            int unmatchedTargetCount = targetAssets.Count;
            bool hasUnmatchedBaseGameObject = false;
            bool hasUnmatchedTargetGameObject = false;
            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                if ((bi & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
                var b = baselineAssets[bi];
                var key = (b.RelativeFilePath, b.SerializedFileName ?? string.Empty, b.PathId, b.Type);
                if (!targetByFullKey.TryGetValue(key, out int ti))
                {
                    if (b.Type == ClassIDType.GameObject) hasUnmatchedBaseGameObject = true;
                    continue;
                }

                var match = ClassifyExactIdentityMatch(b, targetAssets[ti], baselineFiles, targetFiles, matchedByContainer: false);
                if (b.Type == ClassIDType.GameObject && !identicalFiles.Contains(b.RelativeFilePath)
                    && match.ChangeKind is not (SnapshotAssetChangeKind.UnchangedMetadataOnly or SnapshotAssetChangeKind.UnchangedContentVerified))
                {
                    hasUnmatchedBaseGameObject = true;
                    continue;
                }

                baselineMatched[bi] = true;
                targetMatched[ti] = true;
                unmatchedBaseCount--;
                unmatchedTargetCount--;
                RecordEntry(match, fileAssetStats);
            }

            targetByFullKey.Clear();
            targetByFullKey = null!;

            // Secondary exact key within the same file ignoring SerializedFileName when unique.
            if (unmatchedBaseCount > 0 && unmatchedTargetCount > 0)
            {
                var unmatchedBaseByFilePathId = new Dictionary<(string RelativeFilePath, long PathId, ClassIDType Type), int>();
                var unmatchedTargetByFilePathId = new Dictionary<(string RelativeFilePath, long PathId, ClassIDType Type), int>();
                for (int bi = 0; bi < baselineAssets.Count; bi++)
                {
                    if (baselineMatched[bi]) continue;
                    var b = baselineAssets[bi];
                    if (b.Type != ClassIDType.GameObject)
                    {
                        AddUniqueIndex(unmatchedBaseByFilePathId, (b.RelativeFilePath, b.PathId, b.Type), bi);
                    }
                }
                for (int ti = 0; ti < targetAssets.Count; ti++)
                {
                    if (targetMatched[ti]) continue;
                    var t = targetAssets[ti];
                    if (t.Type == ClassIDType.GameObject)
                    {
                        hasUnmatchedTargetGameObject = true;
                    }
                    else
                    {
                        AddUniqueIndex(unmatchedTargetByFilePathId, (t.RelativeFilePath, t.PathId, t.Type), ti);
                    }
                }

                foreach (var (key, bi) in unmatchedBaseByFilePathId)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (bi >= 0
                        && unmatchedTargetByFilePathId.TryGetValue(key, out int ti)
                        && ti >= 0)
                    {
                        baselineMatched[bi] = true;
                        targetMatched[ti] = true;
                        unmatchedBaseCount--;
                        unmatchedTargetCount--;
                        RecordEntry(ClassifyExactIdentityMatch(baselineAssets[bi], targetAssets[ti], baselineFiles, targetFiles, matchedByContainer: false), fileAssetStats);
                    }
                }

                unmatchedBaseByFilePathId.Clear();
                unmatchedTargetByFilePathId.Clear();
            }

            // Unique (ContainerPath, Type) among remaining unmatched assets.
            if (unmatchedBaseCount > 0 && unmatchedTargetCount > 0)
            {
                var unmatchedBaseByContainer = new Dictionary<(string ContainerPath, ClassIDType Type), int>();
                var unmatchedTargetByContainer = new Dictionary<(string ContainerPath, ClassIDType Type), int>();
                for (int bi = 0; bi < baselineAssets.Count; bi++)
                {
                    if (baselineMatched[bi]) continue;
                    var b = baselineAssets[bi];
                    if (!string.IsNullOrEmpty(b.ContainerPath))
                    {
                        AddUniqueIndex(unmatchedBaseByContainer, (b.ContainerPath, b.Type), bi);
                    }
                }
                for (int ti = 0; ti < targetAssets.Count; ti++)
                {
                    if (targetMatched[ti]) continue;
                    var t = targetAssets[ti];
                    if (!string.IsNullOrEmpty(t.ContainerPath))
                    {
                        AddUniqueIndex(unmatchedTargetByContainer, (t.ContainerPath, t.Type), ti);
                    }
                }

                foreach (var (key, bi) in unmatchedBaseByContainer)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (bi >= 0
                        && unmatchedTargetByContainer.TryGetValue(key, out int ti)
                        && ti >= 0)
                    {
                        baselineMatched[bi] = true;
                        targetMatched[ti] = true;
                        unmatchedBaseCount--;
                        unmatchedTargetCount--;
                        RecordEntry(ClassifyExactIdentityMatch(baselineAssets[bi], targetAssets[ti], baselineFiles, targetFiles, matchedByContainer: true), fileAssetStats);
                    }
                }

                unmatchedBaseByContainer.Clear();
                unmatchedTargetByContainer.Clear();
            }

            // Rebuilt scenes can recycle GameObject PathIds. Only count names across GameObjects
            // when at least one GameObject remains unmatched on both sides.
            if (hasUnmatchedBaseGameObject && hasUnmatchedTargetGameObject && unmatchedBaseCount > 0 && unmatchedTargetCount > 0)
            {
                var baselineGameObjects = CountUniqueGameObjectsByName(baselineAssets, cancellationToken);
                var targetGameObjects = CountUniqueGameObjectsByName(targetAssets, cancellationToken);
                foreach (var (key, bi) in baselineGameObjects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (bi < 0
                        || !targetGameObjects.TryGetValue(key, out int ti)
                        || ti < 0
                        || baselineMatched[bi]
                        || targetMatched[ti])
                    {
                        continue;
                    }

                    var b = baselineAssets[bi];
                    var t = targetAssets[ti];
                    bool scopedIdMatches = b.PathId == t.PathId
                        && string.Equals(b.SerializedFileName, t.SerializedFileName, StringComparison.Ordinal);
                    if (scopedIdMatches)
                    {
                        RecordEntry(ClassifyExactIdentityMatch(b, t, baselineFiles, targetFiles, matchedByContainer: false), fileAssetStats);
                    }
                    else if (string.Equals(b.StructuralFingerprint, t.StructuralFingerprint, StringComparison.Ordinal))
                    {
                        bool sameContent = !string.IsNullOrEmpty(b.ContentHash)
                            && string.Equals(b.ContentHash, t.ContentHash, StringComparison.Ordinal);
                        RecordEntry(
                            sameContent
                                ? ClassifyContentHashMatch(b, t, baselineFiles, targetFiles)
                                : ClassifyStructuralOnlyMatch(b, t, "matched by unique GameObject name and matching structure in the same file"),
                            fileAssetStats);
                    }
                    else
                    {
                        continue;
                    }

                    baselineMatched[bi] = true;
                    targetMatched[ti] = true;
                    unmatchedBaseCount--;
                    unmatchedTargetCount--;
                }

                baselineGameObjects.Clear();
                targetGameObjects.Clear();
            }

            // Match remaining unmatched assets of same Type by exact ContentHash.
            if (unmatchedBaseCount > 0 && unmatchedTargetCount > 0)
            {
                var unmatchedBaseByContent = new Dictionary<(ClassIDType Type, string ContentHash), IndexList>();
                var unmatchedTargetByContent = new Dictionary<(ClassIDType Type, string ContentHash), IndexList>();

                for (int bi = 0; bi < baselineAssets.Count; bi++)
                {
                    if (baselineMatched[bi]) continue;
                    var b = baselineAssets[bi];
                    if (!string.IsNullOrEmpty(b.ContentHash))
                    {
                        AddToIndexList(unmatchedBaseByContent, (b.Type, b.ContentHash), bi);
                    }
                }
                if (unmatchedBaseByContent.Count > 0)
                {
                    for (int ti = 0; ti < targetAssets.Count; ti++)
                    {
                        if (targetMatched[ti]) continue;
                        var t = targetAssets[ti];
                        if (!string.IsNullOrEmpty(t.ContentHash))
                        {
                            AddToIndexList(unmatchedTargetByContent, (t.Type, t.ContentHash), ti);
                        }
                    }

                    foreach (var (key, baseIndices) in unmatchedBaseByContent)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!unmatchedTargetByContent.TryGetValue(key, out var targetIndices))
                        {
                            continue;
                        }

                        var pairs = PairByBestAffinity(baselineAssets, targetAssets, baseIndices, targetIndices, cancellationToken);
                        foreach (var (bi, ti) in pairs)
                        {
                            baselineMatched[bi] = true;
                            targetMatched[ti] = true;
                            unmatchedBaseCount--;
                            unmatchedTargetCount--;
                            RecordEntry(ClassifyContentHashMatch(baselineAssets[bi], targetAssets[ti], baselineFiles, targetFiles), fileAssetStats);
                        }
                    }
                }

                unmatchedBaseByContent.Clear();
                unmatchedTargetByContent.Clear();
            }

            // Match remaining unmatched streamed assets by exact SemanticPayloadHash.
            if (unmatchedBaseCount > 0 && unmatchedTargetCount > 0)
            {
                var unmatchedBaseBySemantic = new Dictionary<(ClassIDType Type, string SemanticPayloadHash), IndexList>();
                for (int bi = 0; bi < baselineAssets.Count; bi++)
                {
                    if (baselineMatched[bi]) continue;
                    var b = baselineAssets[bi];
                    if (!string.IsNullOrEmpty(b.SemanticPayloadHash))
                    {
                        AddToIndexList(unmatchedBaseBySemantic, (b.Type, b.SemanticPayloadHash), bi);
                    }
                }

                if (unmatchedBaseBySemantic.Count > 0)
                {
                    var unmatchedTargetBySemantic = new Dictionary<(ClassIDType Type, string SemanticPayloadHash), IndexList>();
                    for (int ti = 0; ti < targetAssets.Count; ti++)
                    {
                        if (targetMatched[ti]) continue;
                        var t = targetAssets[ti];
                        if (!string.IsNullOrEmpty(t.SemanticPayloadHash))
                        {
                            AddToIndexList(unmatchedTargetBySemantic, (t.Type, t.SemanticPayloadHash), ti);
                        }
                    }

                    foreach (var (key, baseIndices) in unmatchedBaseBySemantic)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!unmatchedTargetBySemantic.TryGetValue(key, out var targetIndices))
                        {
                            continue;
                        }

                        var pairs = PairByBestAffinity(baselineAssets, targetAssets, baseIndices, targetIndices, cancellationToken);
                        foreach (var (bi, ti) in pairs)
                        {
                            baselineMatched[bi] = true;
                            targetMatched[ti] = true;
                            unmatchedBaseCount--;
                            unmatchedTargetCount--;
                            RecordEntry(ClassifyContentHashMatch(baselineAssets[bi], targetAssets[ti], baselineFiles, targetFiles), fileAssetStats);
                        }
                    }

                    unmatchedTargetBySemantic.Clear();
                }

                unmatchedBaseBySemantic.Clear();
            }

            // Match remaining unmatched assets of same Type by unique StructuralFingerprint.
            if (unmatchedBaseCount > 0 && unmatchedTargetCount > 0)
            {
                var unmatchedBaseByStructure = new Dictionary<(ClassIDType Type, string StructuralFingerprint), int>();
                var unmatchedTargetByStructure = new Dictionary<(ClassIDType Type, string StructuralFingerprint), int>();

                for (int bi = 0; bi < baselineAssets.Count; bi++)
                {
                    if (baselineMatched[bi]) continue;
                    var b = baselineAssets[bi];
                    if (b.Type != ClassIDType.GameObject && !string.IsNullOrEmpty(b.StructuralFingerprint))
                    {
                        AddUniqueIndex(unmatchedBaseByStructure, (b.Type, b.StructuralFingerprint), bi);
                    }
                }
                if (unmatchedBaseByStructure.Count > 0)
                {
                    for (int ti = 0; ti < targetAssets.Count; ti++)
                    {
                        if (targetMatched[ti]) continue;
                        var t = targetAssets[ti];
                        if (t.Type != ClassIDType.GameObject && !string.IsNullOrEmpty(t.StructuralFingerprint))
                        {
                            AddUniqueIndex(unmatchedTargetByStructure, (t.Type, t.StructuralFingerprint), ti);
                        }
                    }

                    foreach (var (key, bi) in unmatchedBaseByStructure)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (bi >= 0
                            && unmatchedTargetByStructure.TryGetValue(key, out int ti)
                            && ti >= 0)
                        {
                            baselineMatched[bi] = true;
                            targetMatched[ti] = true;
                            unmatchedBaseCount--;
                            unmatchedTargetCount--;
                            RecordEntry(ClassifyStructuralOnlyMatch(baselineAssets[bi], targetAssets[ti]), fileAssetStats);
                        }
                    }

                    unmatchedTargetByStructure.Clear();
                }

                unmatchedBaseByStructure.Clear();
            }

            // Remaining unmatched entries become Removed or Added.
            if (unmatchedBaseCount > 0)
            {
                for (int bi = 0; bi < baselineAssets.Count; bi++)
                {
                    if (baselineMatched[bi]) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    var b = baselineAssets[bi];
                    RecordEntry(new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Removed,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Removed,
                        Confidence = SnapshotMatchConfidence.ExactIdentity,
                        BaselineAsset = b,
                        TargetAsset = null,
                        ChangedFields = new[] { "Removed" },
                        Reason = $"Asset removed from '{b.RelativeFilePath}' (PathId={b.PathId}, {b.ByteSize.ToString("N0", CultureInfo.InvariantCulture)} B)"
                    }, fileAssetStats);
                }
            }

            if (unmatchedTargetCount > 0)
            {
                for (int ti = 0; ti < targetAssets.Count; ti++)
                {
                    if (targetMatched[ti]) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    var t = targetAssets[ti];
                    RecordEntry(new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Added,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Added,
                        Confidence = SnapshotMatchConfidence.ExactIdentity,
                        BaselineAsset = null,
                        TargetAsset = t,
                        ChangedFields = new[] { "Added" },
                        Reason = $"Asset added in '{t.RelativeFilePath}' (PathId={t.PathId}, +{t.ByteSize.ToString("N0", CultureInfo.InvariantCulture)} B)"
                    }, fileAssetStats);
                }
            }

            results.Sort(CompareAssetDiffEntries);

            if (skippedUnchangedVerified > 0)
            {
                countsByKind[SnapshotAssetChangeKind.UnchangedContentVerified] = skippedUnchangedVerified;
            }
            if (skippedUnchangedMetadata > 0)
            {
                countsByKind[SnapshotAssetChangeKind.UnchangedMetadataOnly] = skippedUnchangedMetadata;
            }
            countsBySemantic[SnapshotSemanticChangeKind.Unchanged] = skippedUnchangedVerified + skippedUnchangedMetadata;
            verifiedAssetsCount = skippedVerifiedAssets;
            unverifiedAssetsCount = skippedUnverifiedAssets;

            return results;
        }

        private static Dictionary<(string RelativeFilePath, string Name), int> CountUniqueGameObjectsByName(
            IReadOnlyList<PortableSnapshotAssetEntry> assets,
            CancellationToken cancellationToken)
        {
            var unique = new Dictionary<(string RelativeFilePath, string Name), int>();
            for (int i = 0; i < assets.Count; i++)
            {
                if ((i & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var asset = assets[i];
                if (asset.Type == ClassIDType.GameObject && !string.IsNullOrEmpty(asset.Name))
                {
                    AddUniqueIndex(unique, (asset.RelativeFilePath, asset.Name), i);
                }
            }

            return unique;
        }

        private static SnapshotAssetDiffEntry ClassifyExactIdentityMatch(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles,
            bool matchedByContainer)
        {
            var changedFields = CollectAssetFieldChanges(baseline, target);
            var fileDiff = InspectFileLevelChanges(baseline, target, baselineFiles, targetFiles);
            var packagingChanges = fileDiff.LegacyPackagingChanges;

            var bothHaveContentHash = !string.IsNullOrEmpty(baseline.ContentHash) && !string.IsNullOrEmpty(target.ContentHash);
            var contentEqual = bothHaveContentHash && string.Equals(baseline.ContentHash, target.ContentHash, StringComparison.Ordinal);
            var contentDifferent = bothHaveContentHash && !contentEqual;

            var bothHaveSemanticHash = !string.IsNullOrEmpty(baseline.SemanticPayloadHash) && !string.IsNullOrEmpty(target.SemanticPayloadHash);
            var semanticEqual = bothHaveSemanticHash && string.Equals(baseline.SemanticPayloadHash, target.SemanticPayloadHash, StringComparison.Ordinal);

            var byteStartMoved = baseline.ByteStart.HasValue && target.ByteStart.HasValue && baseline.ByteStart.Value != target.ByteStart.Value;
            var externalOffsetMoved = baseline.ExternalStreamOffset.HasValue && target.ExternalStreamOffset.HasValue
                && baseline.ExternalStreamOffset.Value != target.ExternalStreamOffset.Value;
            var externalPathChanged = !string.IsNullOrEmpty(baseline.ExternalStreamPath) && !string.IsNullOrEmpty(target.ExternalStreamPath)
                && !string.Equals(baseline.ExternalStreamPath, target.ExternalStreamPath, StringComparison.Ordinal);
            var externalStreamMoved = externalOffsetMoved || externalPathChanged;
            var isRelocated = byteStartMoved || externalStreamMoved;

            var semanticPayloadIdenticalViaExternalRelocation = contentDifferent && semanticEqual && externalStreamMoved;
            var payloadVerifiedIdentical = contentEqual || semanticPayloadIdenticalViaExternalRelocation;

            var fileChanged = !string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal);
            var containerChanged = !string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal);
            var nameChanged = !string.Equals(baseline.Name, target.Name, StringComparison.Ordinal);
            var structuralChanged = !string.Equals(baseline.StructuralFingerprint, target.StructuralFingerprint, StringComparison.Ordinal);
            var sizeChanged = baseline.ByteSize != target.ByteSize;

            if (contentDifferent && !semanticPayloadIdenticalViaExternalRelocation)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Modified,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Modified,
                    Confidence = SnapshotMatchConfidence.ExactIdentity,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = MergeFields(changedFields, packagingChanges),
                    Reason = matchedByContainer
                        ? $"Matched by unique container path '{baseline.ContainerPath}'; content hash changed"
                        : "Content hash changed"
                };
            }

            if (payloadVerifiedIdentical)
            {
                if (fileChanged || containerChanged)
                {
                    if (packagingChanges.Count > 0)
                    {
                        return new SnapshotAssetDiffEntry
                        {
                            ChangeKind = SnapshotAssetChangeKind.Repackaged,
                            SemanticChangeKind = SnapshotSemanticChangeKind.Repacked,
                            Confidence = SnapshotMatchConfidence.ProvenContentHash,
                            ContentVerified = true,
                            BaselineAsset = baseline,
                            TargetAsset = target,
                            ChangedFields = MergeFields(changedFields, packagingChanges),
                            Reason = $"Identical content hash across repackaged container ({string.Join(", ", packagingChanges)})"
                        };
                    }

                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Moved,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Moved,
                        Confidence = matchedByContainer ? SnapshotMatchConfidence.ProvenContentHash : SnapshotMatchConfidence.ExactIdentity,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = changedFields,
                        Reason = BuildMoveReason(baseline, target, "identical content hash")
                    };
                }

                if (nameChanged)
                {
                    if (packagingChanges.Count > 0)
                    {
                        return new SnapshotAssetDiffEntry
                        {
                            ChangeKind = SnapshotAssetChangeKind.Repackaged,
                            SemanticChangeKind = SnapshotSemanticChangeKind.Repacked,
                            Confidence = SnapshotMatchConfidence.ProvenContentHash,
                            ContentVerified = true,
                            BaselineAsset = baseline,
                            TargetAsset = target,
                            ChangedFields = MergeFields(changedFields, packagingChanges),
                            Reason = $"Identical content hash across repackaged container ({string.Join(", ", packagingChanges)})"
                        };
                    }

                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Renamed,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Renamed,
                        Confidence = SnapshotMatchConfidence.ExactIdentity,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = changedFields,
                        Reason = $"Renamed '{baseline.Name}' -> '{target.Name}' with identical content hash"
                    };
                }

                if (structuralChanged || (sizeChanged && !semanticPayloadIdenticalViaExternalRelocation))
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Modified,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Modified,
                        Confidence = SnapshotMatchConfidence.ExactIdentity,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = changedFields,
                        Reason = "Metadata or structural fingerprint changed"
                    };
                }

                if (fileDiff.CompressionChanged
                    && !fileDiff.ContainerKindChanged
                    && !fileDiff.HasMetadataChange
                    && !fileDiff.CabChanged
                    && !isRelocated)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Repackaged,
                        SemanticChangeKind = SnapshotSemanticChangeKind.CompressionOnly,
                        Confidence = SnapshotMatchConfidence.ProvenContentHash,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = MergeFields(changedFields, packagingChanges),
                        Reason = $"Compression changed only ({fileDiff.BaselineCompression} -> {fileDiff.TargetCompression}); identical content hash"
                    };
                }

                if (fileDiff.HasMetadataChange
                    && !fileDiff.CompressionChanged
                    && !fileDiff.ContainerKindChanged
                    && !fileDiff.CabChanged)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.MetadataOnly,
                        SemanticChangeKind = SnapshotSemanticChangeKind.MetadataOnly,
                        Confidence = SnapshotMatchConfidence.ProvenContentHash,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = MergeFields(changedFields, fileDiff.MetadataChanges),
                        Reason = $"Metadata changed only ({string.Join(", ", fileDiff.MetadataChanges)}); identical content hash"
                    };
                }

                if (packagingChanges.Count > 0)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Repackaged,
                        SemanticChangeKind = isRelocated ? SnapshotSemanticChangeKind.Relocated : SnapshotSemanticChangeKind.Repacked,
                        Confidence = SnapshotMatchConfidence.ProvenContentHash,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = MergeFields(changedFields, fileDiff.AllFileChanges),
                        Reason = isRelocated
                            ? $"Relocated across repacked container ({string.Join(", ", packagingChanges)}; {BuildRelocationDetail(baseline, target)})"
                            : $"Identical content hash across repacked container ({string.Join(", ", packagingChanges)})"
                    };
                }

                if (isRelocated)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Relocated,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Relocated,
                        Confidence = semanticPayloadIdenticalViaExternalRelocation
                            ? SnapshotMatchConfidence.ProvenContentHash
                            : SnapshotMatchConfidence.ExactIdentity,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = MergeFields(changedFields, fileDiff.RepackOnlyChanges),
                        Reason = BuildRelocationReason(baseline, target, semanticPayloadIdenticalViaExternalRelocation)
                    };
                }

                if (fileDiff.BundleBytesChanged)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Repackaged,
                        SemanticChangeKind = SnapshotSemanticChangeKind.Repacked,
                        Confidence = SnapshotMatchConfidence.ProvenContentHash,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = MergeFields(changedFields, fileDiff.RepackOnlyChanges),
                        Reason = "Identical content hash across repacked container (same codec; container bytes changed)"
                    };
                }

                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.UnchangedContentVerified,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Unchanged,
                    Confidence = SnapshotMatchConfidence.ExactIdentity,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = "Identical content hash (verified)"
                };
            }

            // Metadata-only comparison (at least one snapshot omits ContentHash): NEVER report UnchangedContentVerified.
            if (structuralChanged || sizeChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Modified,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Modified,
                    Confidence = SnapshotMatchConfidence.ExactIdentity,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = MergeFields(changedFields, packagingChanges),
                    Reason = "Structural fingerprint or byte size changed (content hashes unavailable)"
                };
            }

            if (fileChanged || containerChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Moved,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Moved,
                    Confidence = SnapshotMatchConfidence.ExactIdentity,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = MergeFields(changedFields, packagingChanges),
                    Reason = BuildMoveReason(baseline, target, "metadata matched; content not verified")
                };
            }

            if (nameChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Renamed,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Renamed,
                    Confidence = SnapshotMatchConfidence.ExactIdentity,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = MergeFields(changedFields, packagingChanges),
                    Reason = $"Renamed '{baseline.Name}' -> '{target.Name}' (metadata matched; content not verified)"
                };
            }

            return new SnapshotAssetDiffEntry
            {
                ChangeKind = SnapshotAssetChangeKind.UnchangedMetadataOnly,
                SemanticChangeKind = SnapshotSemanticChangeKind.Unchanged,
                Confidence = SnapshotMatchConfidence.ExactIdentity,
                BaselineAsset = baseline,
                TargetAsset = target,
                ChangedFields = MergeFields(changedFields, packagingChanges),
                Reason = isRelocated
                    ? $"Metadata and structural fingerprint match ({BuildRelocationDetail(baseline, target)}; content not verified)"
                    : "Metadata and structural fingerprint match (content not verified)"
            };
        }

        private static SnapshotAssetDiffEntry ClassifyContentHashMatch(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles)
        {
            var changedFields = CollectAssetFieldChanges(baseline, target);
            var fileDiff = InspectFileLevelChanges(baseline, target, baselineFiles, targetFiles);
            var packagingChanges = fileDiff.LegacyPackagingChanges;
            var fileChanged = !string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal);
            var containerChanged = !string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal);
            var nameChanged = !string.Equals(baseline.Name, target.Name, StringComparison.Ordinal);
            var isRelocated = IsRelocatedPair(baseline, target);

            if (packagingChanges.Count > 0)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Repackaged,
                    SemanticChangeKind = isRelocated ? SnapshotSemanticChangeKind.Relocated : SnapshotSemanticChangeKind.Repacked,
                    Confidence = SnapshotMatchConfidence.ProvenContentHash,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = MergeFields(changedFields, fileDiff.AllFileChanges),
                    Reason = $"Proven identical content hash across repackaged container ({string.Join(", ", packagingChanges)})"
                };
            }

            if (fileChanged || containerChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Moved,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Moved,
                    Confidence = SnapshotMatchConfidence.ProvenContentHash,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = BuildMoveReason(baseline, target, "proven identical content hash")
                };
            }

            if (nameChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Renamed,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Renamed,
                    Confidence = SnapshotMatchConfidence.ProvenContentHash,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = $"Renamed '{baseline.Name}' -> '{target.Name}' (proven identical content hash)"
                };
            }

            // Same file, same container, same name, different PathId with identical content hash.
            if (baselineFiles.TryGetValue(baseline.RelativeFilePath, out var bFile)
                && IsBundleContainerKind(bFile.ContainerKind))
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Repackaged,
                    SemanticChangeKind = isRelocated ? SnapshotSemanticChangeKind.Relocated : SnapshotSemanticChangeKind.Repacked,
                    Confidence = SnapshotMatchConfidence.ProvenContentHash,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = MergeFields(changedFields, fileDiff.RepackOnlyChanges),
                    Reason = $"Proven identical content hash with reassigned PathId ({baseline.PathId} -> {target.PathId}) in bundle"
                };
            }

            if (isRelocated)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Relocated,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Relocated,
                    Confidence = SnapshotMatchConfidence.ProvenContentHash,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = $"Relocated ({BuildRelocationDetail(baseline, target)}) with reassigned PathId ({baseline.PathId} -> {target.PathId}) and proven identical payload"
                };
            }

            return new SnapshotAssetDiffEntry
            {
                ChangeKind = SnapshotAssetChangeKind.UnchangedContentVerified,
                SemanticChangeKind = SnapshotSemanticChangeKind.Unchanged,
                Confidence = SnapshotMatchConfidence.ProvenContentHash,
                ContentVerified = true,
                BaselineAsset = baseline,
                TargetAsset = target,
                ChangedFields = changedFields,
                Reason = $"Proven identical content hash with reassigned PathId ({baseline.PathId} -> {target.PathId})"
            };
        }

        private static SnapshotAssetDiffEntry ClassifyStructuralOnlyMatch(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            string matchReason = "matched by unique structural fingerprint only")
        {
            var changedFields = CollectAssetFieldChanges(baseline, target);
            var fileChanged = !string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal);
            var containerChanged = !string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal);
            var nameChanged = !string.Equals(baseline.Name, target.Name, StringComparison.Ordinal);
            var bothHaveContentHash = !string.IsNullOrEmpty(baseline.ContentHash) && !string.IsNullOrEmpty(target.ContentHash);

            string caveat = $"{matchReason}, byte-identical content not proven";

            if (fileChanged || containerChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Moved,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Moved,
                    Confidence = SnapshotMatchConfidence.StructuralFingerprintOnly,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = BuildMoveReason(baseline, target, caveat)
                };
            }

            if (nameChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Renamed,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Renamed,
                    Confidence = SnapshotMatchConfidence.StructuralFingerprintOnly,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = $"Renamed '{baseline.Name}' -> '{target.Name}' ({caveat})"
                };
            }

            if (bothHaveContentHash)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Modified,
                    SemanticChangeKind = SnapshotSemanticChangeKind.Modified,
                    Confidence = SnapshotMatchConfidence.StructuralFingerprintOnly,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = $"Content hash changed with reassigned PathId ({caveat})"
                };
            }

            return new SnapshotAssetDiffEntry
            {
                ChangeKind = SnapshotAssetChangeKind.UnchangedMetadataOnly,
                SemanticChangeKind = SnapshotSemanticChangeKind.Unchanged,
                Confidence = SnapshotMatchConfidence.StructuralFingerprintOnly,
                BaselineAsset = baseline,
                TargetAsset = target,
                ChangedFields = changedFields,
                Reason = $"Metadata unchanged with reassigned PathId ({caveat})"
            };
        }

        private static FileLevelChangeInfo InspectFileLevelChanges(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles)
        {
            var legacyPackaging = new List<string>(4);
            var metadataChanges = new List<string>(4);
            var repackOnly = new List<string>(2);
            var allChanges = new List<string>(8);

            bool containerKindChanged = false;
            bool compressionChanged = false;
            bool cabChanged = false;
            bool bundleBytesChanged = false;
            string baselineCompression = string.Empty;
            string targetCompression = string.Empty;

            baselineFiles.TryGetValue(baseline.RelativeFilePath, out var bFile);
            targetFiles.TryGetValue(target.RelativeFilePath, out var tFile);

            if (bFile != null && tFile != null)
            {
                if (!string.IsNullOrEmpty(bFile.ContainerKind)
                    && !string.IsNullOrEmpty(tFile.ContainerKind)
                    && !string.Equals(bFile.ContainerKind, tFile.ContainerKind, StringComparison.Ordinal))
                {
                    containerKindChanged = true;
                    legacyPackaging.Add("ContainerKind");
                    allChanges.Add("ContainerKind");
                }

                baselineCompression = bFile.CompressionKind ?? string.Empty;
                targetCompression = tFile.CompressionKind ?? string.Empty;
                if (baselineCompression.Length > 0 && targetCompression.Length > 0
                    && !string.Equals(baselineCompression, targetCompression, StringComparison.OrdinalIgnoreCase))
                {
                    compressionChanged = true;
                    legacyPackaging.Add("CompressionKind");
                    allChanges.Add("CompressionKind");
                }

                if (bFile.HasTypeTrees.HasValue
                    && tFile.HasTypeTrees.HasValue
                    && bFile.HasTypeTrees.Value != tFile.HasTypeTrees.Value)
                {
                    legacyPackaging.Add("HasTypeTrees");
                    metadataChanges.Add("HasTypeTrees");
                    allChanges.Add("HasTypeTrees");
                }

                if (!string.Equals(bFile.UnityVersion, tFile.UnityVersion, StringComparison.Ordinal))
                {
                    metadataChanges.Add("UnityVersion");
                    allChanges.Add("UnityVersion");
                }

                if (bFile.FormatVersion != tFile.FormatVersion)
                {
                    metadataChanges.Add("FormatVersion");
                    allChanges.Add("FormatVersion");
                }

                if (bFile.BundleFormatVersion.HasValue
                    && tFile.BundleFormatVersion.HasValue
                    && bFile.BundleFormatVersion.Value != tFile.BundleFormatVersion.Value)
                {
                    metadataChanges.Add("BundleFormatVersion");
                    allChanges.Add("BundleFormatVersion");
                }

                // Bundle internal CAB layout changed while logical asset path and name stayed the same.
                if (IsBundleContainerKind(bFile.ContainerKind)
                    && IsBundleContainerKind(tFile.ContainerKind)
                    && !string.IsNullOrEmpty(baseline.SerializedFileName)
                    && !string.IsNullOrEmpty(target.SerializedFileName)
                    && !string.Equals(baseline.SerializedFileName, target.SerializedFileName, StringComparison.Ordinal)
                    && string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal)
                    && string.Equals(baseline.Name, target.Name, StringComparison.Ordinal))
                {
                    cabChanged = true;
                    legacyPackaging.Add("SerializedFileName");
                    allChanges.Add("SerializedFileName");
                }

                if (string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal)
                    && IsBundleContainerKind(bFile.ContainerKind)
                    && IsBundleContainerKind(tFile.ContainerKind))
                {
                    bool shaChanged = !string.IsNullOrEmpty(bFile.FileSha256)
                        && !string.IsNullOrEmpty(tFile.FileSha256)
                        && !string.Equals(bFile.FileSha256, tFile.FileSha256, StringComparison.Ordinal);
                    bool sizeChanged = bFile.FileSize != tFile.FileSize;
                    if (shaChanged || sizeChanged)
                    {
                        bundleBytesChanged = true;
                        if (shaChanged)
                        {
                            repackOnly.Add("FileSha256");
                            allChanges.Add("FileSha256");
                        }
                        if (sizeChanged)
                        {
                            repackOnly.Add("FileSize");
                            allChanges.Add("FileSize");
                        }
                    }
                }
            }

            return new FileLevelChangeInfo(
                legacyPackaging,
                metadataChanges,
                repackOnly,
                allChanges,
                containerKindChanged,
                compressionChanged,
                cabChanged,
                bundleBytesChanged,
                baselineCompression,
                targetCompression);
        }

        private static bool IsRelocatedPair(PortableSnapshotAssetEntry baseline, PortableSnapshotAssetEntry target)
        {
            if (baseline.ByteStart.HasValue && target.ByteStart.HasValue && baseline.ByteStart.Value != target.ByteStart.Value)
            {
                return true;
            }

            if (baseline.ExternalStreamOffset.HasValue && target.ExternalStreamOffset.HasValue
                && baseline.ExternalStreamOffset.Value != target.ExternalStreamOffset.Value)
            {
                return true;
            }

            if (!string.IsNullOrEmpty(baseline.ExternalStreamPath) && !string.IsNullOrEmpty(target.ExternalStreamPath)
                && !string.Equals(baseline.ExternalStreamPath, target.ExternalStreamPath, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static string BuildRelocationDetail(PortableSnapshotAssetEntry baseline, PortableSnapshotAssetEntry target)
        {
            var parts = new List<string>(3);
            if (baseline.ByteStart.HasValue && target.ByteStart.HasValue && baseline.ByteStart.Value != target.ByteStart.Value)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"ByteStart {baseline.ByteStart.Value} -> {target.ByteStart.Value}"));
            }
            if (baseline.ExternalStreamOffset.HasValue && target.ExternalStreamOffset.HasValue
                && baseline.ExternalStreamOffset.Value != target.ExternalStreamOffset.Value)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"ExternalStreamOffset {baseline.ExternalStreamOffset.Value} -> {target.ExternalStreamOffset.Value}"));
            }
            if (!string.IsNullOrEmpty(baseline.ExternalStreamPath) && !string.IsNullOrEmpty(target.ExternalStreamPath)
                && !string.Equals(baseline.ExternalStreamPath, target.ExternalStreamPath, StringComparison.Ordinal))
            {
                parts.Add($"ExternalStreamPath '{baseline.ExternalStreamPath}' -> '{target.ExternalStreamPath}'");
            }
            return parts.Count > 0 ? string.Join("; ", parts) : "offset shifted";
        }

        private static string BuildRelocationReason(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            bool viaExternalSemanticHash)
        {
            var detail = BuildRelocationDetail(baseline, target);
            return viaExternalSemanticHash
                ? $"Relocated external stream data ({detail}) with identical semantic payload hash"
                : $"Relocated ({detail}) with identical content hash";
        }

        private static bool IsFileMetadataField(string fieldName) => fieldName is
            "UnityVersion" or "FormatVersion" or "BundleFormatVersion" or "HasTypeTrees";

        private static bool IsBundleContainerKind(string? containerKind)
        {
            if (string.IsNullOrEmpty(containerKind))
            {
                return false;
            }

            return containerKind.Equals("UnityFS", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityRaw", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityWeb", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("TuanjieWeb", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityArchive", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityBundle", StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> CollectAssetFieldChanges(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target)
        {
            var changes = new List<string>(11);
            if (!string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal)) changes.Add("RelativeFilePath");
            if (!string.Equals(baseline.SerializedFileName ?? string.Empty, target.SerializedFileName ?? string.Empty, StringComparison.Ordinal)) changes.Add("SerializedFileName");
            if (baseline.PathId != target.PathId) changes.Add("PathId");
            if (!string.Equals(baseline.Name, target.Name, StringComparison.Ordinal)) changes.Add("Name");
            if (!string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal)) changes.Add("ContainerPath");
            if (baseline.ByteSize != target.ByteSize) changes.Add("ByteSize");
            if (baseline.ByteStart.HasValue && target.ByteStart.HasValue && baseline.ByteStart.Value != target.ByteStart.Value) changes.Add("ByteStart");
            if (baseline.ExternalStreamOffset.HasValue && target.ExternalStreamOffset.HasValue
                && baseline.ExternalStreamOffset.Value != target.ExternalStreamOffset.Value)
            {
                changes.Add("ExternalStreamOffset");
            }
            if (!string.IsNullOrEmpty(baseline.ExternalStreamPath) && !string.IsNullOrEmpty(target.ExternalStreamPath)
                && !string.Equals(baseline.ExternalStreamPath, target.ExternalStreamPath, StringComparison.Ordinal))
            {
                changes.Add("ExternalStreamPath");
            }
            if (!string.Equals(baseline.StructuralFingerprint, target.StructuralFingerprint, StringComparison.Ordinal)) changes.Add("StructuralFingerprint");
            if (!string.IsNullOrEmpty(baseline.ContentHash)
                && !string.IsNullOrEmpty(target.ContentHash)
                && !string.Equals(baseline.ContentHash, target.ContentHash, StringComparison.Ordinal))
            {
                changes.Add("ContentHash");
            }

            return changes;
        }

        private static IReadOnlyList<string> MergeFields(List<string> primary, List<string> extra)
        {
            if (extra.Count == 0)
            {
                return primary;
            }

            var merged = new List<string>(primary.Count + extra.Count);
            merged.AddRange(primary);
            for (int i = 0; i < extra.Count; i++)
            {
                if (!merged.Contains(extra[i], StringComparer.Ordinal))
                {
                    merged.Add(extra[i]);
                }
            }

            return merged;
        }

        private static string BuildMoveReason(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            string detail)
        {
            var parts = new List<string>(2);
            if (!string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal))
            {
                parts.Add($"file '{baseline.RelativeFilePath}' -> '{target.RelativeFilePath}'");
            }
            if (!string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal))
            {
                parts.Add($"container '{baseline.ContainerPath}' -> '{target.ContainerPath}'");
            }

            return $"Moved ({string.Join("; ", parts)}; {detail})";
        }

        private static List<(int BaseIndex, int TargetIndex)> PairByBestAffinity(
            IReadOnlyList<PortableSnapshotAssetEntry> baselineAssets,
            IReadOnlyList<PortableSnapshotAssetEntry> targetAssets,
            IndexList baseIndices,
            IndexList targetIndices,
            CancellationToken cancellationToken)
        {
            if (baseIndices.Count == 1 && targetIndices.Count == 1)
            {
                return new List<(int, int)>(1) { (baseIndices[0], targetIndices[0]) };
            }

            bool baseHasContainer = false;
            bool baseHasName = false;
            var firstBase = baselineAssets[baseIndices[0]];
            string? firstContainer = firstBase.ContainerPath;
            string? firstName = firstBase.Name;
            long firstPathId = firstBase.PathId;
            string? firstFile = firstBase.RelativeFilePath;
            string? firstSf = firstBase.SerializedFileName;
            bool allSameContainer = !string.IsNullOrEmpty(firstContainer);
            bool allSameName = !string.IsNullOrEmpty(firstName);
            bool allSamePathId = true;
            bool allSameFile = true;
            bool allSameSf = true;

            for (int i = 0; i < baseIndices.Count; i++)
            {
                var a = baselineAssets[baseIndices[i]];
                if (!string.IsNullOrEmpty(a.ContainerPath)) baseHasContainer = true;
                if (!string.IsNullOrEmpty(a.Name)) baseHasName = true;
                if (allSameContainer && !string.Equals(a.ContainerPath, firstContainer, StringComparison.Ordinal)) allSameContainer = false;
                if (allSameName && !string.Equals(a.Name, firstName, StringComparison.Ordinal)) allSameName = false;
                if (allSamePathId && a.PathId != firstPathId) allSamePathId = false;
                if (allSameFile && !string.Equals(a.RelativeFilePath, firstFile, StringComparison.Ordinal)) allSameFile = false;
                if (allSameSf && !string.Equals(a.SerializedFileName, firstSf, StringComparison.Ordinal)) allSameSf = false;
            }

            bool targetHasContainer = false;
            bool targetHasName = false;
            for (int j = 0; j < targetIndices.Count; j++)
            {
                var a = targetAssets[targetIndices[j]];
                if (!string.IsNullOrEmpty(a.ContainerPath)) targetHasContainer = true;
                if (!string.IsNullOrEmpty(a.Name)) targetHasName = true;
                if (allSameContainer && !string.Equals(a.ContainerPath, firstContainer, StringComparison.Ordinal)) allSameContainer = false;
                if (allSameName && !string.Equals(a.Name, firstName, StringComparison.Ordinal)) allSameName = false;
                if (allSamePathId && a.PathId != firstPathId) allSamePathId = false;
                if (allSameFile && !string.Equals(a.RelativeFilePath, firstFile, StringComparison.Ordinal)) allSameFile = false;
                if (allSameSf && !string.Equals(a.SerializedFileName, firstSf, StringComparison.Ordinal)) allSameSf = false;
            }

            int possibleMask = 7;
            if (baseHasContainer && targetHasContainer) possibleMask |= 16;
            if (baseHasName && targetHasName) possibleMask |= 8;

            int constantMask = 0;
            if (allSameContainer) constantMask |= 16;
            if (allSameName) constantMask |= 8;
            if (allSamePathId) constantMask |= 4;
            if (allSameFile) constantMask |= 2;
            if (allSameSf) constantMask |= 1;

            var usedBaseline = new bool[baseIndices.Count];
            var usedTarget = new bool[targetIndices.Count];
            int pairCount = Math.Min(baseIndices.Count, targetIndices.Count);
            var pairs = new List<(int, int)>(pairCount);
            var targetsByKey = new Dictionary<(string? Container, string? Name, long PathId, string? File, string? SerializedFile), Queue<int>>();
            for (int score = possibleMask; score >= 0 && pairs.Count < pairCount; score--)
            {
                if ((score & ~possibleMask) != 0 || (score & constantMask) != constantMask)
                {
                    continue;
                }

                targetsByKey.Clear();
                for (int j = 0; j < targetIndices.Count; j++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (usedTarget[j] || GetAffinityKey(targetAssets[targetIndices[j]], score) is not { } key)
                    {
                        continue;
                    }

                    if (!targetsByKey.TryGetValue(key, out var indices))
                    {
                        targetsByKey[key] = indices = new Queue<int>(1);
                    }
                    indices.Enqueue(j);
                }

                if (targetsByKey.Count == 0)
                {
                    continue;
                }

                for (int i = 0; i < baseIndices.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (usedBaseline[i]
                        || GetAffinityKey(baselineAssets[baseIndices[i]], score) is not { } key
                        || !targetsByKey.TryGetValue(key, out var indices)
                        || !indices.TryDequeue(out int j))
                    {
                        continue;
                    }

                    usedBaseline[i] = true;
                    usedTarget[j] = true;
                    pairs.Add((baseIndices[i], targetIndices[j]));
                }
            }

            return pairs;
        }

        private static (string? Container, string? Name, long PathId, string? File, string? SerializedFile)? GetAffinityKey(
            PortableSnapshotAssetEntry asset,
            int score)
        {
            bool matchContainer = (score & 16) != 0;
            bool matchName = (score & 8) != 0;
            if ((matchContainer && string.IsNullOrEmpty(asset.ContainerPath)) || (matchName && string.IsNullOrEmpty(asset.Name)))
            {
                return null;
            }

            return (
                matchContainer ? asset.ContainerPath : null,
                matchName ? asset.Name : null,
                (score & 4) != 0 ? asset.PathId : 0,
                (score & 2) != 0 ? asset.RelativeFilePath : null,
                (score & 1) != 0 ? asset.SerializedFileName : null);
        }

        private static void AddUniqueIndex<TKey>(Dictionary<TKey, int> dict, TKey key, int index)
            where TKey : notnull
        {
            if (dict.TryAdd(key, index))
            {
                return;
            }

            dict[key] = -1;
        }

        private static void AddToIndexList<TKey>(Dictionary<TKey, IndexList> dict, TKey key, int index)
            where TKey : notnull
        {
            if (!dict.TryGetValue(key, out var list))
            {
                dict[key] = new IndexList { First = index };
                return;
            }

            list.Add(index);
            dict[key] = list;
        }

        private static int CompareAssetDiffEntries(SnapshotAssetDiffEntry a, SnapshotAssetDiffEntry b)
        {
            int cmp = GetAssetSortRank(a.ChangeKind).CompareTo(GetAssetSortRank(b.ChangeKind));
            if (cmp != 0) return cmp;

            var effA = a.TargetAsset ?? a.BaselineAsset!;
            var effB = b.TargetAsset ?? b.BaselineAsset!;
            cmp = ((int)effA.Type).CompareTo((int)effB.Type);
            if (cmp != 0) return cmp;

            cmp = string.CompareOrdinal(effA.RelativeFilePath, effB.RelativeFilePath);
            if (cmp != 0) return cmp;

            cmp = string.CompareOrdinal(effA.Name, effB.Name);
            if (cmp != 0) return cmp;

            return effA.PathId.CompareTo(effB.PathId);
        }

        private static int GetFileSortRank(SnapshotFileChangeKind kind) => kind switch
        {
            SnapshotFileChangeKind.Added => 0,
            SnapshotFileChangeKind.Removed => 1,
            SnapshotFileChangeKind.Modified => 2,
            SnapshotFileChangeKind.Repacked => 3,
            SnapshotFileChangeKind.CompressionOnly => 4,
            SnapshotFileChangeKind.MetadataOnly => 5,
            _ => 6
        };

        private static int GetAssetSortRank(SnapshotAssetChangeKind kind) => kind switch
        {
            SnapshotAssetChangeKind.Added => 0,
            SnapshotAssetChangeKind.Removed => 1,
            SnapshotAssetChangeKind.Modified => 2,
            SnapshotAssetChangeKind.Renamed => 3,
            SnapshotAssetChangeKind.Moved => 4,
            SnapshotAssetChangeKind.Relocated => 5,
            SnapshotAssetChangeKind.Repackaged => 6,
            SnapshotAssetChangeKind.CompressionOnly => 7,
            SnapshotAssetChangeKind.MetadataOnly => 8,
            SnapshotAssetChangeKind.UnchangedMetadataOnly => 9,
            _ => 10
        };

        private struct FileCounts
        {
            public int Added;
            public int Removed;
            public int Modified;
            public int Unchanged;
            public int Repacked;
            public int CompressionOnly;
            public int MetadataOnly;
        }

        private struct FileAssetDiffSummary
        {
            public int MatchedCount;
            public bool HasContentOrMembershipChanges;
            public bool HasUnverifiedAssets;
            public bool HasRelocatedAssets;
        }

        private sealed class FileLevelChangeInfo
        {
            public FileLevelChangeInfo(
                List<string> legacyPackagingChanges,
                List<string> metadataChanges,
                List<string> repackOnlyChanges,
                List<string> allFileChanges,
                bool containerKindChanged,
                bool compressionChanged,
                bool cabChanged,
                bool bundleBytesChanged,
                string baselineCompression,
                string targetCompression)
            {
                LegacyPackagingChanges = legacyPackagingChanges;
                MetadataChanges = metadataChanges;
                RepackOnlyChanges = repackOnlyChanges;
                AllFileChanges = allFileChanges;
                ContainerKindChanged = containerKindChanged;
                CompressionChanged = compressionChanged;
                CabChanged = cabChanged;
                BundleBytesChanged = bundleBytesChanged;
                BaselineCompression = baselineCompression;
                TargetCompression = targetCompression;
            }

            public List<string> LegacyPackagingChanges { get; }
            public List<string> MetadataChanges { get; }
            public List<string> RepackOnlyChanges { get; }
            public List<string> AllFileChanges { get; }
            public bool ContainerKindChanged { get; }
            public bool CompressionChanged { get; }
            public bool CabChanged { get; }
            public bool BundleBytesChanged { get; }
            public string BaselineCompression { get; }
            public string TargetCompression { get; }
            public bool HasMetadataChange => MetadataChanges.Count > 0;
        }
    }
}
