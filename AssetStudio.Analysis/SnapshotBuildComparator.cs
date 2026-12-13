using System;
using System.Collections.Generic;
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
    public enum SnapshotAssetChangeKind
    {
        UnchangedContentVerified = 0,
        UnchangedMetadataOnly = 1,
        Modified = 2,
        Added = 3,
        Removed = 4,
        Renamed = 5,
        Moved = 6,
        Repackaged = 7
    }

    public enum SnapshotFileChangeKind
    {
        Unchanged = 0,
        Added = 1,
        Removed = 2,
        Modified = 3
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
        public SnapshotMatchConfidence Confidence { get; init; }
        public bool ContentVerified { get; init; }
        public PortableSnapshotAssetEntry? BaselineAsset { get; init; }
        public PortableSnapshotAssetEntry? TargetAsset { get; init; }
        public IReadOnlyList<string> ChangedFields { get; init; } = Array.Empty<string>();
        public string Reason { get; init; } = string.Empty;
    }

    public sealed class SnapshotBuildComparisonReport
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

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

        public int UnchangedContentVerifiedCount { get; init; }
        public int UnchangedMetadataOnlyCount { get; init; }
        public int ModifiedCount { get; init; }
        public int AddedCount { get; init; }
        public int RemovedCount { get; init; }
        public int RenamedCount { get; init; }
        public int MovedCount { get; init; }
        public int RepackagedCount { get; init; }

        public IReadOnlyDictionary<SnapshotAssetChangeKind, int> CountsByChangeKind { get; init; }
            = new Dictionary<SnapshotAssetChangeKind, int>();

        public int GetCount(SnapshotAssetChangeKind kind)
        {
            return CountsByChangeKind.TryGetValue(kind, out var count) ? count : 0;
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
            sb.AppendLine($"Files: +{AddedFilesCount} added, -{RemovedFilesCount} removed, ~{ModifiedFilesCount} modified, ={UnchangedFilesCount} unchanged");
            sb.AppendLine("Assets:");
            sb.AppendLine($"  UnchangedContentVerified: {UnchangedContentVerifiedCount}");
            sb.AppendLine($"  UnchangedMetadataOnly: {UnchangedMetadataOnlyCount}");
            sb.AppendLine($"  Modified: {ModifiedCount}");
            sb.AppendLine($"  Added: {AddedCount}");
            sb.AppendLine($"  Removed: {RemovedCount}");
            sb.AppendLine($"  Renamed: {RenamedCount}");
            sb.AppendLine($"  Moved: {MovedCount}");
            sb.AppendLine($"  Repackaged: {RepackagedCount}");
            return sb.ToString();
        }

        public string ToJson()
        {
            return JsonSerializer.Serialize(this, JsonOptions);
        }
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
                    var json = File.ReadAllTextAsync(path, cancellationToken).GetAwaiter().GetResult();
                    return PortableBuildSnapshotBuilder.FromJson(json, cancellationToken);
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
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);

            PortableBuildSnapshotBuilder.EnsureValid(baseline, cancellationToken);
            PortableBuildSnapshotBuilder.EnsureValid(target, cancellationToken);

            var baselineFilesByPath = baseline.Files.ToDictionary(static f => f.RelativePath, StringComparer.Ordinal);
            var targetFilesByPath = target.Files.ToDictionary(static f => f.RelativePath, StringComparer.Ordinal);

            var fileDiffs = CompareFiles(baselineFilesByPath, targetFilesByPath, cancellationToken, out var fileCounts);
            var assetDiffs = CompareAssets(baseline, target, baselineFilesByPath, targetFilesByPath, cancellationToken);

            var countsByKind = new Dictionary<SnapshotAssetChangeKind, int>
            {
                [SnapshotAssetChangeKind.UnchangedContentVerified] = 0,
                [SnapshotAssetChangeKind.UnchangedMetadataOnly] = 0,
                [SnapshotAssetChangeKind.Modified] = 0,
                [SnapshotAssetChangeKind.Added] = 0,
                [SnapshotAssetChangeKind.Removed] = 0,
                [SnapshotAssetChangeKind.Renamed] = 0,
                [SnapshotAssetChangeKind.Moved] = 0,
                [SnapshotAssetChangeKind.Repackaged] = 0
            };

            int verifiedAssetsCount = 0;
            int unverifiedAssetsCount = 0;
            for (int i = 0; i < assetDiffs.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = assetDiffs[i];
                countsByKind[entry.ChangeKind]++;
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
                UnchangedContentVerifiedCount = countsByKind[SnapshotAssetChangeKind.UnchangedContentVerified],
                UnchangedMetadataOnlyCount = countsByKind[SnapshotAssetChangeKind.UnchangedMetadataOnly],
                ModifiedCount = countsByKind[SnapshotAssetChangeKind.Modified],
                AddedCount = countsByKind[SnapshotAssetChangeKind.Added],
                RemovedCount = countsByKind[SnapshotAssetChangeKind.Removed],
                RenamedCount = countsByKind[SnapshotAssetChangeKind.Renamed],
                MovedCount = countsByKind[SnapshotAssetChangeKind.Moved],
                RepackagedCount = countsByKind[SnapshotAssetChangeKind.Repackaged],
                CountsByChangeKind = countsByKind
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
            CancellationToken cancellationToken,
            out FileCounts counts)
        {
            counts = default;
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
                var changed = new List<string>(8);
                if (bFile.FileSize != tFile.FileSize) changed.Add("FileSize");
                if (hasBothHashes && !string.Equals(bFile.FileSha256, tFile.FileSha256, StringComparison.Ordinal)) changed.Add("FileSha256");
                if (!string.Equals(bFile.UnityVersion, tFile.UnityVersion, StringComparison.Ordinal)) changed.Add("UnityVersion");
                if (bFile.FormatVersion != tFile.FormatVersion) changed.Add("FormatVersion");
                if (!string.Equals(bFile.ContainerKind, tFile.ContainerKind, StringComparison.Ordinal)) changed.Add("ContainerKind");
                if (bFile.ObjectCount != tFile.ObjectCount) changed.Add("ObjectCount");
                if (bFile.HasTypeTrees.HasValue && tFile.HasTypeTrees.HasValue && bFile.HasTypeTrees != tFile.HasTypeTrees) changed.Add("HasTypeTrees");
                if (!string.IsNullOrEmpty(bFile.CompressionKind) && !string.IsNullOrEmpty(tFile.CompressionKind)
                    && !string.Equals(bFile.CompressionKind, tFile.CompressionKind, StringComparison.Ordinal))
                {
                    changed.Add("CompressionKind");
                }

                if (changed.Count > 0)
                {
                    counts.Modified++;
                    diffs.Add(new SnapshotFileDiffEntry
                    {
                        RelativePath = path,
                        ChangeKind = SnapshotFileChangeKind.Modified,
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
                    counts.Unchanged++;
                    diffs.Add(new SnapshotFileDiffEntry
                    {
                        RelativePath = path,
                        ChangeKind = SnapshotFileChangeKind.Unchanged,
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

        private static List<SnapshotAssetDiffEntry> CompareAssets(
            PortableBuildSnapshot baseline,
            PortableBuildSnapshot target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles,
            CancellationToken cancellationToken)
        {
            var baselineAssets = baseline.Assets;
            var targetAssets = target.Assets;
            var baselineMatched = new bool[baselineAssets.Count];
            var targetMatched = new bool[targetAssets.Count];
            var results = new List<SnapshotAssetDiffEntry>(Math.Max(baselineAssets.Count, targetAssets.Count));
            var identicalFiles = new HashSet<string>(baselineFiles.Values.Where(b =>
                !string.IsNullOrEmpty(b.FileSha256)
                && targetFiles.TryGetValue(b.RelativePath, out var t)
                && string.Equals(b.FileSha256, t.FileSha256, StringComparison.Ordinal)).Select(static f => f.RelativePath),
                StringComparer.Ordinal);

            // -----------------------------------------------------------------
            // Step 1a: Exact stable key (RelativeFilePath, SerializedFileName, PathId, Type)
            //          then unique (RelativeFilePath, PathId, Type) for in-place rebuilt bundles.
            // -----------------------------------------------------------------
            var targetByFullKey = new Dictionary<(string RelativeFilePath, string SerializedFileName, long PathId, ClassIDType Type), int>(targetAssets.Count);
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var t = targetAssets[ti];
                var key = (t.RelativeFilePath, t.SerializedFileName ?? string.Empty, t.PathId, t.Type);
                targetByFullKey.Add(key, ti);
            }

            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var b = baselineAssets[bi];
                var key = (b.RelativeFilePath, b.SerializedFileName ?? string.Empty, b.PathId, b.Type);
                if (!targetByFullKey.TryGetValue(key, out int ti))
                {
                    continue;
                }

                var match = ClassifyExactIdentityMatch(b, targetAssets[ti], baselineFiles, targetFiles, matchedByContainer: false);
                // Rebuilt scenes can recycle IDs. Keep unchanged entries even when their names repeat.
                if (b.Type == ClassIDType.GameObject && !identicalFiles.Contains(b.RelativeFilePath)
                    && match.ChangeKind is not (SnapshotAssetChangeKind.UnchangedMetadataOnly or SnapshotAssetChangeKind.UnchangedContentVerified))
                {
                    continue;
                }

                baselineMatched[bi] = true;
                targetMatched[ti] = true;
                results.Add(match);
            }

            // Secondary exact key within the same file ignoring SerializedFileName when unique (e.g. bundle CAB hash changed in-place).
            var unmatchedBaseByFilePathId = new Dictionary<(string RelativeFilePath, long PathId, ClassIDType Type), List<int>>();
            var unmatchedTargetByFilePathId = new Dictionary<(string RelativeFilePath, long PathId, ClassIDType Type), List<int>>();
            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                if (baselineMatched[bi]) continue;
                var b = baselineAssets[bi];
                if (b.Type != ClassIDType.GameObject)
                {
                    AddToGroup(unmatchedBaseByFilePathId, (b.RelativeFilePath, b.PathId, b.Type), bi);
                }
            }
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if (targetMatched[ti]) continue;
                var t = targetAssets[ti];
                if (t.Type != ClassIDType.GameObject)
                {
                    AddToGroup(unmatchedTargetByFilePathId, (t.RelativeFilePath, t.PathId, t.Type), ti);
                }
            }

            foreach (var (key, baseIndices) in unmatchedBaseByFilePathId)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (baseIndices.Count == 1
                    && unmatchedTargetByFilePathId.TryGetValue(key, out var targetIndices)
                    && targetIndices.Count == 1)
                {
                    int bi = baseIndices[0];
                    int ti = targetIndices[0];
                    baselineMatched[bi] = true;
                    targetMatched[ti] = true;
                    results.Add(ClassifyExactIdentityMatch(baselineAssets[bi], targetAssets[ti], baselineFiles, targetFiles, matchedByContainer: false));
                }
            }

            // -----------------------------------------------------------------
            // Step 1b: Unique (ContainerPath, Type) among remaining unmatched assets.
            // -----------------------------------------------------------------
            var unmatchedBaseByContainer = new Dictionary<(string ContainerPath, ClassIDType Type), List<int>>();
            var unmatchedTargetByContainer = new Dictionary<(string ContainerPath, ClassIDType Type), List<int>>();
            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                if (baselineMatched[bi]) continue;
                var b = baselineAssets[bi];
                if (!string.IsNullOrEmpty(b.ContainerPath))
                {
                    AddToGroup(unmatchedBaseByContainer, (b.ContainerPath, b.Type), bi);
                }
            }
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if (targetMatched[ti]) continue;
                var t = targetAssets[ti];
                if (!string.IsNullOrEmpty(t.ContainerPath))
                {
                    AddToGroup(unmatchedTargetByContainer, (t.ContainerPath, t.Type), ti);
                }
            }

            foreach (var (key, baseIndices) in unmatchedBaseByContainer)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (baseIndices.Count == 1
                    && unmatchedTargetByContainer.TryGetValue(key, out var targetIndices)
                    && targetIndices.Count == 1)
                {
                    int bi = baseIndices[0];
                    int ti = targetIndices[0];
                    baselineMatched[bi] = true;
                    targetMatched[ti] = true;
                    results.Add(ClassifyExactIdentityMatch(baselineAssets[bi], targetAssets[ti], baselineFiles, targetFiles, matchedByContainer: true));
                }
            }

            // Rebuilt scenes can recycle GameObject PathIds. A unique name within the source file
            // can support a match when either the scoped ID or the structural fingerprint agrees.
            var baselineGameObjects = GroupGameObjectsByName(baselineAssets, cancellationToken);
            var targetGameObjects = GroupGameObjectsByName(targetAssets, cancellationToken);
            foreach (var (key, baselineIndices) in baselineGameObjects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (baselineIndices.Count != 1
                    || !targetGameObjects.TryGetValue(key, out var targetIndices)
                    || targetIndices.Count != 1)
                {
                    continue;
                }

                int bi = baselineIndices[0];
                int ti = targetIndices[0];
                if (baselineMatched[bi] || targetMatched[ti])
                {
                    continue;
                }

                var b = baselineAssets[bi];
                var t = targetAssets[ti];
                bool scopedIdMatches = b.PathId == t.PathId
                    && string.Equals(b.SerializedFileName, t.SerializedFileName, StringComparison.Ordinal);
                if (scopedIdMatches)
                {
                    results.Add(ClassifyExactIdentityMatch(b, t, baselineFiles, targetFiles, matchedByContainer: false));
                }
                else if (string.Equals(b.StructuralFingerprint, t.StructuralFingerprint, StringComparison.Ordinal))
                {
                    bool sameContent = !string.IsNullOrEmpty(b.ContentHash)
                        && string.Equals(b.ContentHash, t.ContentHash, StringComparison.Ordinal);
                    results.Add(sameContent
                        ? ClassifyContentHashMatch(b, t, baselineFiles, targetFiles)
                        : ClassifyStructuralOnlyMatch(b, t,
                            "matched by unique GameObject name and matching structure in the same file"));
                }
                else
                {
                    continue;
                }

                baselineMatched[bi] = true;
                targetMatched[ti] = true;
            }

            // -----------------------------------------------------------------
            // Step 2: Match remaining unmatched assets of same Type by exact ContentHash
            //         (Confidence = ProvenContentHash) -> Renamed, Moved, or Repackaged.
            // -----------------------------------------------------------------
            var unmatchedBaseByContent = new Dictionary<(ClassIDType Type, string ContentHash), List<int>>();
            var unmatchedTargetByContent = new Dictionary<(ClassIDType Type, string ContentHash), List<int>>();

            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                if (baselineMatched[bi]) continue;
                var b = baselineAssets[bi];
                if (!string.IsNullOrEmpty(b.ContentHash))
                {
                    AddToGroup(unmatchedBaseByContent, (b.Type, b.ContentHash), bi);
                }
            }
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if (targetMatched[ti]) continue;
                var t = targetAssets[ti];
                if (!string.IsNullOrEmpty(t.ContentHash))
                {
                    AddToGroup(unmatchedTargetByContent, (t.Type, t.ContentHash), ti);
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
                    results.Add(ClassifyContentHashMatch(baselineAssets[bi], targetAssets[ti], baselineFiles, targetFiles));
                }
            }

            // -----------------------------------------------------------------
            // Step 3: Match remaining unmatched assets of same Type by UNIQUE StructuralFingerprint
            //         (Confidence = StructuralFingerprintOnly) -> Renamed or Moved.
            // -----------------------------------------------------------------
            var unmatchedBaseByStructure = new Dictionary<(ClassIDType Type, string StructuralFingerprint), List<int>>();
            var unmatchedTargetByStructure = new Dictionary<(ClassIDType Type, string StructuralFingerprint), List<int>>();

            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                if (baselineMatched[bi]) continue;
                var b = baselineAssets[bi];
                if (b.Type != ClassIDType.GameObject && !string.IsNullOrEmpty(b.StructuralFingerprint))
                {
                    AddToGroup(unmatchedBaseByStructure, (b.Type, b.StructuralFingerprint), bi);
                }
            }
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if (targetMatched[ti]) continue;
                var t = targetAssets[ti];
                if (t.Type != ClassIDType.GameObject && !string.IsNullOrEmpty(t.StructuralFingerprint))
                {
                    AddToGroup(unmatchedTargetByStructure, (t.Type, t.StructuralFingerprint), ti);
                }
            }

            foreach (var (key, baseIndices) in unmatchedBaseByStructure)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (baseIndices.Count == 1
                    && unmatchedTargetByStructure.TryGetValue(key, out var targetIndices)
                    && targetIndices.Count == 1)
                {
                    int bi = baseIndices[0];
                    int ti = targetIndices[0];
                    baselineMatched[bi] = true;
                    targetMatched[ti] = true;
                    results.Add(ClassifyStructuralOnlyMatch(baselineAssets[bi], targetAssets[ti]));
                }
            }

            // -----------------------------------------------------------------
            // Step 4: Remaining unmatched -> Removed / Added.
            // -----------------------------------------------------------------
            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                if (baselineMatched[bi]) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var b = baselineAssets[bi];
                results.Add(new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Removed,
                    Confidence = SnapshotMatchConfidence.ExactIdentity,
                    BaselineAsset = b,
                    TargetAsset = null,
                    ChangedFields = new[] { "Removed" },
                    Reason = $"Asset removed from '{b.RelativeFilePath}' (PathId={b.PathId}, {b.ByteSize.ToString("N0", CultureInfo.InvariantCulture)} B)"
                });
            }

            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if (targetMatched[ti]) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var t = targetAssets[ti];
                results.Add(new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Added,
                    Confidence = SnapshotMatchConfidence.ExactIdentity,
                    BaselineAsset = null,
                    TargetAsset = t,
                    ChangedFields = new[] { "Added" },
                    Reason = $"Asset added in '{t.RelativeFilePath}' (PathId={t.PathId}, +{t.ByteSize.ToString("N0", CultureInfo.InvariantCulture)} B)"
                });
            }

            results.Sort(CompareAssetDiffEntries);
            return results;
        }

        private static Dictionary<(string RelativeFilePath, string Name), List<int>> GroupGameObjectsByName(
            IReadOnlyList<PortableSnapshotAssetEntry> assets,
            CancellationToken cancellationToken)
        {
            var groups = new Dictionary<(string RelativeFilePath, string Name), List<int>>();
            for (int i = 0; i < assets.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var asset = assets[i];
                if (asset.Type == ClassIDType.GameObject && !string.IsNullOrEmpty(asset.Name))
                {
                    AddToGroup(groups, (asset.RelativeFilePath, asset.Name), i);
                }
            }

            return groups;
        }

        private static SnapshotAssetDiffEntry ClassifyExactIdentityMatch(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles,
            bool matchedByContainer)
        {
            var changedFields = CollectAssetFieldChanges(baseline, target);
            var packagingChanges = DetectPackagingChanges(baseline, target, baselineFiles, targetFiles);
            var bothHaveContentHash = !string.IsNullOrEmpty(baseline.ContentHash) && !string.IsNullOrEmpty(target.ContentHash);
            var contentEqual = bothHaveContentHash && string.Equals(baseline.ContentHash, target.ContentHash, StringComparison.Ordinal);
            var contentDifferent = bothHaveContentHash && !contentEqual;

            var fileChanged = !string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal);
            var containerChanged = !string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal);
            var nameChanged = !string.Equals(baseline.Name, target.Name, StringComparison.Ordinal);
            var structuralChanged = !string.Equals(baseline.StructuralFingerprint, target.StructuralFingerprint, StringComparison.Ordinal);
            var sizeChanged = baseline.ByteSize != target.ByteSize;

            if (contentDifferent)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Modified,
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

            if (contentEqual)
            {
                if (packagingChanges.Count > 0)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Repackaged,
                        Confidence = SnapshotMatchConfidence.ProvenContentHash,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = MergeFields(changedFields, packagingChanges),
                        Reason = $"Identical content hash across repackaged container ({string.Join(", ", packagingChanges)})"
                    };
                }

                if (fileChanged || containerChanged)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Moved,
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
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Renamed,
                        Confidence = SnapshotMatchConfidence.ExactIdentity,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = changedFields,
                        Reason = $"Renamed '{baseline.Name}' -> '{target.Name}' with identical content hash"
                    };
                }

                if (structuralChanged || sizeChanged)
                {
                    return new SnapshotAssetDiffEntry
                    {
                        ChangeKind = SnapshotAssetChangeKind.Modified,
                        Confidence = SnapshotMatchConfidence.ExactIdentity,
                        ContentVerified = true,
                        BaselineAsset = baseline,
                        TargetAsset = target,
                        ChangedFields = changedFields,
                        Reason = "Metadata or structural fingerprint changed"
                    };
                }

                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.UnchangedContentVerified,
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
                Confidence = SnapshotMatchConfidence.ExactIdentity,
                BaselineAsset = baseline,
                TargetAsset = target,
                ChangedFields = MergeFields(changedFields, packagingChanges),
                Reason = "Metadata and structural fingerprint match (content not verified)"
            };
        }

        private static SnapshotAssetDiffEntry ClassifyContentHashMatch(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles)
        {
            var changedFields = CollectAssetFieldChanges(baseline, target);
            var packagingChanges = DetectPackagingChanges(baseline, target, baselineFiles, targetFiles);
            var fileChanged = !string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal);
            var containerChanged = !string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal);
            var nameChanged = !string.Equals(baseline.Name, target.Name, StringComparison.Ordinal);

            if (packagingChanges.Count > 0)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Repackaged,
                    Confidence = SnapshotMatchConfidence.ProvenContentHash,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = MergeFields(changedFields, packagingChanges),
                    Reason = $"Proven identical content hash across repackaged container ({string.Join(", ", packagingChanges)})"
                };
            }

            if (fileChanged || containerChanged)
            {
                return new SnapshotAssetDiffEntry
                {
                    ChangeKind = SnapshotAssetChangeKind.Moved,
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
                    Confidence = SnapshotMatchConfidence.ProvenContentHash,
                    ContentVerified = true,
                    BaselineAsset = baseline,
                    TargetAsset = target,
                    ChangedFields = changedFields,
                    Reason = $"Proven identical content hash with reassigned PathId ({baseline.PathId} -> {target.PathId}) in bundle"
                };
            }

            return new SnapshotAssetDiffEntry
            {
                ChangeKind = SnapshotAssetChangeKind.UnchangedContentVerified,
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
                Confidence = SnapshotMatchConfidence.StructuralFingerprintOnly,
                BaselineAsset = baseline,
                TargetAsset = target,
                ChangedFields = changedFields,
                Reason = $"Metadata unchanged with reassigned PathId ({caveat})"
            };
        }

        private static List<string> DetectPackagingChanges(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target,
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles)
        {
            var changes = new List<string>(4);
            baselineFiles.TryGetValue(baseline.RelativeFilePath, out var bFile);
            targetFiles.TryGetValue(target.RelativeFilePath, out var tFile);

            if (bFile != null && tFile != null)
            {
                if (!string.IsNullOrEmpty(bFile.ContainerKind)
                    && !string.IsNullOrEmpty(tFile.ContainerKind)
                    && !string.Equals(bFile.ContainerKind, tFile.ContainerKind, StringComparison.Ordinal))
                {
                    changes.Add("ContainerKind");
                }

                var bComp = bFile.CompressionKind ?? string.Empty;
                var tComp = tFile.CompressionKind ?? string.Empty;
                if (bComp.Length > 0 && tComp.Length > 0
                    && !string.Equals(bComp, tComp, StringComparison.OrdinalIgnoreCase))
                {
                    changes.Add("CompressionKind");
                }

                if (bFile.HasTypeTrees.HasValue
                    && tFile.HasTypeTrees.HasValue
                    && bFile.HasTypeTrees.Value != tFile.HasTypeTrees.Value)
                {
                    changes.Add("HasTypeTrees");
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
                    changes.Add("SerializedFileName");
                }
            }

            return changes;
        }

        private static bool IsBundleContainerKind(string? containerKind)
        {
            if (string.IsNullOrEmpty(containerKind))
            {
                return false;
            }

            return containerKind.Equals("UnityFS", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityRaw", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityWeb", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityArchive", StringComparison.OrdinalIgnoreCase)
                || containerKind.Equals("UnityBundle", StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> CollectAssetFieldChanges(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target)
        {
            var changes = new List<string>(8);
            if (!string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal)) changes.Add("RelativeFilePath");
            if (!string.Equals(baseline.SerializedFileName ?? string.Empty, target.SerializedFileName ?? string.Empty, StringComparison.Ordinal)) changes.Add("SerializedFileName");
            if (baseline.PathId != target.PathId) changes.Add("PathId");
            if (!string.Equals(baseline.Name, target.Name, StringComparison.Ordinal)) changes.Add("Name");
            if (!string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal)) changes.Add("ContainerPath");
            if (baseline.ByteSize != target.ByteSize) changes.Add("ByteSize");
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
            List<int> baseIndices,
            List<int> targetIndices,
            CancellationToken cancellationToken)
        {
            if (baseIndices.Count == 1 && targetIndices.Count == 1)
            {
                return new List<(int, int)>(1) { (baseIndices[0], targetIndices[0]) };
            }

            var usedBaseline = new bool[baseIndices.Count];
            var usedTarget = new bool[targetIndices.Count];
            int pairCount = Math.Min(baseIndices.Count, targetIndices.Count);
            var pairs = new List<(int, int)>(pairCount);
            // A pair with a higher score was already considered. At this score, equal keys
            // are sufficient, so targets can be visited in input order without listing every pair.
            var targetsByKey = new Dictionary<(string? Container, string? Name, long PathId, string? File, string? SerializedFile), Queue<int>>();
            for (int score = 31; score >= 0 && pairs.Count < pairCount; score--)
            {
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

        private static void AddToGroup<TKey>(Dictionary<TKey, List<int>> dict, TKey key, int index)
            where TKey : notnull
        {
            if (!dict.TryGetValue(key, out var list))
            {
                list = new List<int>(1);
                dict[key] = list;
            }

            list.Add(index);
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
            _ => 3
        };

        private static int GetAssetSortRank(SnapshotAssetChangeKind kind) => kind switch
        {
            SnapshotAssetChangeKind.Added => 0,
            SnapshotAssetChangeKind.Removed => 1,
            SnapshotAssetChangeKind.Modified => 2,
            SnapshotAssetChangeKind.Renamed => 3,
            SnapshotAssetChangeKind.Moved => 4,
            SnapshotAssetChangeKind.Repackaged => 5,
            SnapshotAssetChangeKind.UnchangedMetadataOnly => 6,
            _ => 7
        };

        private struct FileCounts
        {
            public int Added;
            public int Removed;
            public int Modified;
            public int Unchanged;
        }
    }
}
