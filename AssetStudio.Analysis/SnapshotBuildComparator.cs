using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    public sealed class SnapshotFileDiffEntry
    {
        public string RelativePath { get; init; } = string.Empty;
        public SnapshotFileChangeKind ChangeKind { get; init; }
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
            sb.AppendLine($"Content hashes: baseline={BaselineIncludesContentHashes}, target={TargetIncludesContentHashes}");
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
        public static SnapshotBuildComparisonReport Compare(
            PortableBuildSnapshot baseline,
            PortableBuildSnapshot target)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(target);

            PortableBuildSnapshotBuilder.EnsureValid(baseline);
            PortableBuildSnapshotBuilder.EnsureValid(target);

            var baselineFilesByPath = baseline.Files.ToDictionary(static f => f.RelativePath, StringComparer.Ordinal);
            var targetFilesByPath = target.Files.ToDictionary(static f => f.RelativePath, StringComparer.Ordinal);

            var fileDiffs = CompareFiles(baselineFilesByPath, targetFilesByPath, out var fileCounts);
            var assetDiffs = CompareAssets(baseline, target, baselineFilesByPath, targetFilesByPath);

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

            for (int i = 0; i < assetDiffs.Count; i++)
            {
                countsByKind[assetDiffs[i].ChangeKind]++;
            }

            return new SnapshotBuildComparisonReport
            {
                BaselineSnapshotId = baseline.SnapshotId,
                TargetSnapshotId = target.SnapshotId,
                BaselineEngineVersion = baseline.EngineVersion,
                TargetEngineVersion = target.EngineVersion,
                BaselineIncludesContentHashes = baseline.IncludesContentHashes,
                TargetIncludesContentHashes = target.IncludesContentHashes,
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

        private static List<SnapshotFileDiffEntry> CompareFiles(
            Dictionary<string, PortableSnapshotFileEntry> baselineFiles,
            Dictionary<string, PortableSnapshotFileEntry> targetFiles,
            out FileCounts counts)
        {
            counts = default;
            var diffs = new List<SnapshotFileDiffEntry>(baselineFiles.Count + targetFiles.Count);

            foreach (var (path, bFile) in baselineFiles)
            {
                if (!targetFiles.TryGetValue(path, out var tFile))
                {
                    counts.Removed++;
                    diffs.Add(new SnapshotFileDiffEntry
                    {
                        RelativePath = path,
                        ChangeKind = SnapshotFileChangeKind.Removed,
                        BaselineFile = bFile,
                        TargetFile = null,
                        ChangedFields = new[] { "Removed" },
                        Reason = $"File removed ({bFile.FileSize.ToString("N0", CultureInfo.InvariantCulture)} B)"
                    });
                    continue;
                }

                var changed = new List<string>(8);
                if (bFile.FileSize != tFile.FileSize) changed.Add("FileSize");
                if (!string.Equals(bFile.FileSha256, tFile.FileSha256, StringComparison.Ordinal)) changed.Add("FileSha256");
                if (!string.Equals(bFile.UnityVersion, tFile.UnityVersion, StringComparison.Ordinal)) changed.Add("UnityVersion");
                if (bFile.FormatVersion != tFile.FormatVersion) changed.Add("FormatVersion");
                if (!string.Equals(bFile.ContainerKind, tFile.ContainerKind, StringComparison.Ordinal)) changed.Add("ContainerKind");
                if (bFile.ObjectCount != tFile.ObjectCount) changed.Add("ObjectCount");
                if (bFile.HasTypeTrees != tFile.HasTypeTrees) changed.Add("HasTypeTrees");
                if (!string.Equals(bFile.CompressionKind ?? string.Empty, tFile.CompressionKind ?? string.Empty, StringComparison.Ordinal)) changed.Add("CompressionKind");

                if (changed.Count > 0)
                {
                    counts.Modified++;
                    diffs.Add(new SnapshotFileDiffEntry
                    {
                        RelativePath = path,
                        ChangeKind = SnapshotFileChangeKind.Modified,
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
                        BaselineFile = bFile,
                        TargetFile = tFile,
                        ChangedFields = Array.Empty<string>(),
                        Reason = string.IsNullOrEmpty(bFile.FileSha256)
                            ? "File metadata unchanged"
                            : "File SHA-256 identical"
                    });
                }
            }

            foreach (var (path, tFile) in targetFiles)
            {
                if (baselineFiles.ContainsKey(path))
                {
                    continue;
                }

                counts.Added++;
                diffs.Add(new SnapshotFileDiffEntry
                {
                    RelativePath = path,
                    ChangeKind = SnapshotFileChangeKind.Added,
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
            Dictionary<string, PortableSnapshotFileEntry> targetFiles)
        {
            var baselineAssets = baseline.Assets;
            var targetAssets = target.Assets;
            var baselineMatched = new bool[baselineAssets.Count];
            var targetMatched = new bool[targetAssets.Count];
            var results = new List<SnapshotAssetDiffEntry>(Math.Max(baselineAssets.Count, targetAssets.Count));

            // -----------------------------------------------------------------
            // Step 1a: Exact stable key (RelativeFilePath, SerializedFileName, PathId, Type)
            //          then unique (RelativeFilePath, PathId, Type) for in-place rebuilt bundles.
            // -----------------------------------------------------------------
            var targetByFullKey = new Dictionary<(string RelativeFilePath, string SerializedFileName, long PathId, ClassIDType Type), Queue<int>>();
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                var t = targetAssets[ti];
                var key = (t.RelativeFilePath, t.SerializedFileName ?? string.Empty, t.PathId, t.Type);
                if (!targetByFullKey.TryGetValue(key, out var queue))
                {
                    queue = new Queue<int>(1);
                    targetByFullKey[key] = queue;
                }

                queue.Enqueue(ti);
            }

            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                var b = baselineAssets[bi];
                var key = (b.RelativeFilePath, b.SerializedFileName ?? string.Empty, b.PathId, b.Type);
                if (targetByFullKey.TryGetValue(key, out var queue) && queue.Count > 0)
                {
                    int ti = queue.Dequeue();
                    baselineMatched[bi] = true;
                    targetMatched[ti] = true;
                    results.Add(ClassifyExactIdentityMatch(b, targetAssets[ti], baselineFiles, targetFiles, matchedByContainer: false));
                }
            }

            // Secondary exact key within the same file ignoring SerializedFileName when unique (e.g. bundle CAB hash changed in-place).
            var unmatchedBaseByFilePathId = new Dictionary<(string RelativeFilePath, long PathId, ClassIDType Type), List<int>>();
            var unmatchedTargetByFilePathId = new Dictionary<(string RelativeFilePath, long PathId, ClassIDType Type), List<int>>();
            for (int bi = 0; bi < baselineAssets.Count; bi++)
            {
                if (baselineMatched[bi]) continue;
                var b = baselineAssets[bi];
                AddToGroup(unmatchedBaseByFilePathId, (b.RelativeFilePath, b.PathId, b.Type), bi);
            }
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if (targetMatched[ti]) continue;
                var t = targetAssets[ti];
                AddToGroup(unmatchedTargetByFilePathId, (t.RelativeFilePath, t.PathId, t.Type), ti);
            }

            foreach (var (key, baseIndices) in unmatchedBaseByFilePathId)
            {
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
                if (!unmatchedTargetByContent.TryGetValue(key, out var targetIndices))
                {
                    continue;
                }

                var pairs = PairByBestAffinity(baselineAssets, targetAssets, baseIndices, targetIndices);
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
                if (!string.IsNullOrEmpty(b.StructuralFingerprint))
                {
                    AddToGroup(unmatchedBaseByStructure, (b.Type, b.StructuralFingerprint), bi);
                }
            }
            for (int ti = 0; ti < targetAssets.Count; ti++)
            {
                if (targetMatched[ti]) continue;
                var t = targetAssets[ti];
                if (!string.IsNullOrEmpty(t.StructuralFingerprint))
                {
                    AddToGroup(unmatchedTargetByStructure, (t.Type, t.StructuralFingerprint), ti);
                }
            }

            foreach (var (key, baseIndices) in unmatchedBaseByStructure)
            {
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
                BaselineAsset = baseline,
                TargetAsset = target,
                ChangedFields = changedFields,
                Reason = $"Proven identical content hash with reassigned PathId ({baseline.PathId} -> {target.PathId})"
            };
        }

        private static SnapshotAssetDiffEntry ClassifyStructuralOnlyMatch(
            PortableSnapshotAssetEntry baseline,
            PortableSnapshotAssetEntry target)
        {
            var changedFields = CollectAssetFieldChanges(baseline, target);
            var fileChanged = !string.Equals(baseline.RelativeFilePath, target.RelativeFilePath, StringComparison.Ordinal);
            var containerChanged = !string.Equals(baseline.ContainerPath, target.ContainerPath, StringComparison.Ordinal);
            var nameChanged = !string.Equals(baseline.Name, target.Name, StringComparison.Ordinal);
            var bothHaveContentHash = !string.IsNullOrEmpty(baseline.ContentHash) && !string.IsNullOrEmpty(target.ContentHash);

            const string caveat = "matched by unique structural fingerprint only; byte-identical content not proven";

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
                if ((bComp.Length > 0 || tComp.Length > 0)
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
            List<int> targetIndices)
        {
            if (baseIndices.Count == 1 && targetIndices.Count == 1)
            {
                return new List<(int, int)>(1) { (baseIndices[0], targetIndices[0]) };
            }

            var candidates = new List<(int Score, int BaseIndex, int TargetIndex)>(baseIndices.Count * targetIndices.Count);
            for (int i = 0; i < baseIndices.Count; i++)
            {
                int bi = baseIndices[i];
                var b = baselineAssets[bi];
                for (int j = 0; j < targetIndices.Count; j++)
                {
                    int ti = targetIndices[j];
                    var t = targetAssets[ti];
                    int score = 0;
                    if (!string.IsNullOrEmpty(b.ContainerPath) && string.Equals(b.ContainerPath, t.ContainerPath, StringComparison.Ordinal)) score += 16;
                    if (!string.IsNullOrEmpty(b.Name) && string.Equals(b.Name, t.Name, StringComparison.Ordinal)) score += 8;
                    if (b.PathId == t.PathId) score += 4;
                    if (string.Equals(b.RelativeFilePath, t.RelativeFilePath, StringComparison.Ordinal)) score += 2;
                    if (string.Equals(b.SerializedFileName, t.SerializedFileName, StringComparison.Ordinal)) score += 1;
                    candidates.Add((score, bi, ti));
                }
            }

            candidates.Sort(static (x, y) =>
            {
                int cmp = y.Score.CompareTo(x.Score);
                if (cmp != 0) return cmp;
                cmp = x.BaseIndex.CompareTo(y.BaseIndex);
                if (cmp != 0) return cmp;
                return x.TargetIndex.CompareTo(y.TargetIndex);
            });

            var usedBase = new HashSet<int>();
            var usedTarget = new HashSet<int>();
            var pairs = new List<(int, int)>(Math.Min(baseIndices.Count, targetIndices.Count));
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (usedBase.Add(c.BaseIndex))
                {
                    if (usedTarget.Add(c.TargetIndex))
                    {
                        pairs.Add((c.BaseIndex, c.TargetIndex));
                    }
                    else
                    {
                        usedBase.Remove(c.BaseIndex);
                    }
                }
            }

            return pairs;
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
