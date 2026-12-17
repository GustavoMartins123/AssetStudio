using System;
using System.Collections.Generic;

namespace AssetStudio.Indexing
{
    public sealed record IndexingCheckpointFile(
        string RelativePath,
        string OriginalPath,
        long FileSize,
        long LastWriteTimeUtcTicks,
        string ContentFingerprint,
        string Stage,
        DateTime CommittedAtUtc);

    public sealed class IndexingCheckpoint
    {
        public string FolderPath { get; init; } = string.Empty;
        public string FolderSignature { get; init; } = string.Empty;
        public int SchemaVersion { get; init; } = SQLiteProjectIndexCache.SemanticSchemaVersion;
        public string Stage { get; init; } = string.Empty;
        public int TotalFiles { get; init; }
        public DateTime UpdatedAtUtc { get; init; }
        public IReadOnlyList<IndexingCheckpointFile> CommittedFiles { get; init; } = Array.Empty<IndexingCheckpointFile>();
        public int CompletedFiles => CommittedFiles.Count;
    }

    public sealed class IndexingResumePlan
    {
        public bool CanResume { get; init; }
        public string? ResumeBlockedReason { get; init; }
        public IndexingCheckpoint? Checkpoint { get; init; }
        public IReadOnlyList<FolderManifestEntry> SkippedCommittedFiles { get; init; } = Array.Empty<FolderManifestEntry>();
        public IReadOnlyList<FolderManifestEntry> PendingFiles { get; init; } = Array.Empty<FolderManifestEntry>();
        public IReadOnlyList<IndexingCheckpointFile> StaleCommittedFiles { get; init; } = Array.Empty<IndexingCheckpointFile>();
    }

    public sealed class GranularInvalidationResult
    {
        public bool Success { get; init; }
        public int RemovedSourceFileCount { get; init; }
        public int RemovedAssetCount { get; init; }
        public int PreservedSourceFileCount { get; init; }
        public int PreservedAssetCount { get; init; }
        public bool SidecarRefreshed { get; init; }
        public string ActiveSignature { get; init; } = string.Empty;
    }

    public sealed class IncrementalBundleUpdateResult
    {
        public bool Success { get; init; }
        public string Signature { get; init; } = string.Empty;
        public int InvalidatedSourceFileCount { get; init; }
        public int UpsertedHandleCount { get; init; }
        public int PreservedSourceFileCount { get; init; }
        public int TotalAssetCount { get; init; }
        public bool SidecarPublished { get; init; }
    }
}
