using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Analysis
{
    public enum GlobalSearchIndexSource
    {
        None = 0,
        ProjectIndex = 1,
        SqliteCacheHydrated = 2,
        LoadedAssetsFiles = 3
    }

    public enum GlobalSearchCoverageStatus
    {
        Empty = 0,
        CompleteMetadataOnly = 1,
        CompleteWithTextContent = 2,
        PartialResultLimit = 3,
        PartialTextContentLimits = 4,
        Cancelled = 5
    }

    public sealed class GlobalSearchCoverage
    {
        public static readonly GlobalSearchCoverage Empty = new();

        public GlobalSearchIndexSource IndexSource { get; init; } = GlobalSearchIndexSource.None;
        public GlobalSearchCoverageStatus Status { get; init; } = GlobalSearchCoverageStatus.Empty;
        public int IndexedAssetsCount { get; init; }
        public int LoadedAssetsCount { get; init; }
        public int AssetsScannedCount { get; init; }
        public bool TextAssetContentSearchEnabled { get; init; }
        public int TextAssetsEligibleCount { get; init; }
        public int TextAssetsExaminedCount { get; init; }
        public int TextAssetsSkippedBySizeCapCount { get; init; }
        public int TextAssetsSkippedByCountCapCount { get; init; }
        public int TextAssetsUnavailableCount { get; init; }
        public bool ResultLimitReached { get; init; }
        public bool TextAssetCountLimitReached { get; init; }
        public bool WasCancelled { get; init; }
        public IReadOnlyList<string> ExaminedScopes { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> NotExaminedScopes { get; init; } = Array.Empty<string>();
        public string BadgeText { get; init; } = string.Empty;
        public string DetailsText { get; init; } = string.Empty;

        public bool IsPartial =>
            WasCancelled
            || ResultLimitReached
            || TextAssetCountLimitReached
            || TextAssetsSkippedBySizeCapCount > 0
            || TextAssetsSkippedByCountCapCount > 0
            || TextAssetsUnavailableCount > 0;
    }

    public sealed class GlobalSearchQuery
    {
        public const int DefaultMaxResults = 500;
        public const int DefaultMaxTextAssetsScanned = 500;
        public const long DefaultMaxTextAssetBytes = 2L * 1024 * 1024;

        public string QueryText { get; init; } = string.Empty;
        public ClassIDType? TypeFilter { get; init; }
        public bool UseRegex { get; init; }
        public bool SearchTextAssetContents { get; init; }
        public int MaxResults { get; init; } = DefaultMaxResults;
        public bool UnlimitedResults { get; init; }
        public int MaxTextAssetsScanned { get; init; } = DefaultMaxTextAssetsScanned;
        public long MaxTextAssetBytes { get; init; } = DefaultMaxTextAssetBytes;
        public bool ReturnPartialOnCancellation { get; init; }
        public AssetDependencyGraph? DependencyGraph { get; init; }
        public PortableBuildSnapshot? SnapshotForContentHashes { get; init; }
        public IReadOnlyDictionary<string, string>? ContentHashesByUniqueId { get; init; }
    }

    public sealed class GlobalSearchHit
    {
        public string AssetUniqueId { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string Container { get; init; } = string.Empty;
        public string SerializedFileName { get; init; } = string.Empty;
        public string OriginalPath { get; init; } = string.Empty;
        public long PathId { get; init; }
        public long ByteSize { get; init; }
        public string MatchReason { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public long MatchByteOffset { get; init; } = -1;

        public string PathIdText => PathId != 0
            ? PathId.ToString(CultureInfo.InvariantCulture)
            : "-";

        public bool IsNavigable => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;
    }

    public sealed class GlobalSearchResult
    {
        public static readonly GlobalSearchResult Empty = new();

        public IReadOnlyList<GlobalSearchHit> Hits { get; init; } = Array.Empty<GlobalSearchHit>();
        public int TotalScannedAssets { get; init; }
        public int TextAssetsScanned { get; init; }
        public int TextAssetsSkippedBySizeCap { get; init; }
        public bool IsTruncated { get; init; }
        public bool WasCancelled { get; init; }
        public long ElapsedMs { get; init; }
        public string? ErrorMessage { get; init; }
        public string Summary { get; init; } = "Enter a query to search project assets.";
        public GlobalSearchCoverage Coverage { get; init; } = GlobalSearchCoverage.Empty;
    }

    public static class GlobalProjectQueryService
    {
        public const long MaxTextAssetBytes = GlobalSearchQuery.DefaultMaxTextAssetBytes;
        public const int MaxTextAssetsScanned = GlobalSearchQuery.DefaultMaxTextAssetsScanned;
        private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(250);

        public static GlobalSearchResult SearchAssets(
            GlobalSearchQuery query,
            ProjectIndex? projectIndex,
            AssetsManager? assetsManager = null,
            SQLiteProjectIndexCache? sqliteCache = null,
            string? folderPath = null,
            string? signature = null,
            CancellationToken ct = default)
        {
            return SearchAssetsCore(query, projectIndex, assetsManager, sqliteCache, folderPath, signature, textContentOverride: null, ct);
        }

        internal static GlobalSearchResult SearchAssetsWithContentReader(
            GlobalSearchQuery query,
            ProjectIndex? projectIndex,
            AssetsManager? assetsManager,
            Func<AssetHandle, byte[]?>? textContentOverride,
            CancellationToken ct = default)
        {
            return SearchAssetsCore(query, projectIndex, assetsManager, null, null, null, textContentOverride, ct);
        }

        public static SemanticGraphUsageResult FindWhoUsesAsset(
            SQLiteProjectIndexCache? sqliteCache,
            string? folderPath,
            string? signature,
            string assetUniqueId,
            ClassIDType assetType,
            string? assetName = null,
            int maxResults = SQLiteProjectIndexCache.DefaultAnalysisGraphMaxResults)
        {
            if (sqliteCache == null
                || string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature))
            {
                return new SemanticGraphUsageResult
                {
                    QueryKind = "Unavailable",
                    TargetAssetUniqueId = assetUniqueId ?? string.Empty,
                    TargetName = string.IsNullOrWhiteSpace(assetName) ? (assetUniqueId ?? string.Empty) : assetName,
                    TargetType = assetType,
                    Summary = "Semantic usage graph requires an indexed project with an active SQLite cache."
                };
            }

            return sqliteCache.GetAssetUsageSummary(
                folderPath,
                signature,
                assetUniqueId ?? string.Empty,
                assetType,
                assetName,
                maxResults);
        }

        private static GlobalSearchResult SearchAssetsCore(
            GlobalSearchQuery? query,
            ProjectIndex? projectIndex,
            AssetsManager? assetsManager,
            SQLiteProjectIndexCache? sqliteCache,
            string? folderPath,
            string? signature,
            Func<AssetHandle, byte[]?>? textContentOverride,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            query ??= new GlobalSearchQuery();
            var maxResults = query.UnlimitedResults
                ? int.MaxValue
                : (query.MaxResults > 0 ? query.MaxResults : GlobalSearchQuery.DefaultMaxResults);
            var maxTextBytes = query.MaxTextAssetBytes > 0 ? query.MaxTextAssetBytes : MaxTextAssetBytes;
            var maxTextCount = query.MaxTextAssetsScanned > 0 ? query.MaxTextAssetsScanned : MaxTextAssetsScanned;

            if (!TryParseQuery(query, out var parsed, out var parseError))
            {
                sw.Stop();
                return new GlobalSearchResult
                {
                    ErrorMessage = parseError,
                    Summary = parseError ?? "Invalid search query.",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            if (parsed.IsEmpty && !query.TypeFilter.HasValue)
            {
                sw.Stop();
                return new GlobalSearchResult
                {
                    Summary = "Enter a query term, filter (pathid:, guid:, type:, file:, container:, size:, hash:, uses:, usedby:, -exclude), or choose an asset type.",
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }

            var relationContext = BuildRelationFilterContext(parsed, query, assetsManager, sqliteCache, folderPath, signature, ct);
            var hashContext = BuildHashLookupContext(parsed, query);

            // Ensure we have a ProjectIndex or stream directly from a validated .idx sidecar when metadata-only search suffices.
            var indexSource = GlobalSearchIndexSource.None;
            var effectiveIndex = projectIndex ?? assetsManager?.ProjectIndex;
            MmapProjectIndexSnapshot? streamingSidecar = null;
            var requiresMaterializedIndex = query.SearchTextAssetContents || hashContext != null || parsed.IncludeGuids.Count > 0;
            if (effectiveIndex != null && effectiveIndex.Count > 0)
            {
                indexSource = GlobalSearchIndexSource.ProjectIndex;
            }
            else if (sqliteCache != null
                && !string.IsNullOrWhiteSpace(folderPath)
                && !string.IsNullOrWhiteSpace(signature))
            {
                if (!requiresMaterializedIndex
                    && TryOpenValidatedSidecarSnapshot(sqliteCache, folderPath, signature, out streamingSidecar))
                {
                    indexSource = GlobalSearchIndexSource.SqliteCacheHydrated;
                }
                else
                {
                    var hydrated = new ProjectIndex();
                    if (sqliteCache.LoadIndexCacheIntoProjectIndex(folderPath, signature, hydrated, out _))
                    {
                        effectiveIndex = hydrated;
                        indexSource = GlobalSearchIndexSource.SqliteCacheHydrated;
                    }
                }
            }

            var loadedAssetsCount = CountLoadedAssets(assetsManager);
            var indexedAssetsCount = streamingSidecar?.RecordCount ?? effectiveIndex?.Count ?? 0;

            var hits = new List<GlobalSearchHit>(Math.Min(64, maxResults));
            var hitUniqueIds = new HashSet<string>(StringComparer.Ordinal);
            var totalScanned = 0;
            var textEligible = 0;
            var textScanned = 0;
            var textSkippedByCap = 0;
            var textSkippedByCountCap = 0;
            var textUnavailable = 0;
            var resultLimitReached = false;
            var textCountLimitReached = false;
            var wasCancelled = false;

            try
            {
                if (streamingSidecar != null)
                {
                    ScanSidecarSnapshot(
                        streamingSidecar,
                        parsed,
                        query,
                        relationContext,
                        maxResults,
                        hits,
                        hitUniqueIds,
                        ref totalScanned,
                        ref resultLimitReached,
                        ct);
                }
                else if (effectiveIndex != null && effectiveIndex.Count > 0)
                {
                    ScanArena(
                        effectiveIndex,
                        assetsManager,
                        parsed,
                        query,
                        relationContext,
                        hashContext,
                        maxResults,
                        maxTextCount,
                        maxTextBytes,
                        textContentOverride,
                        hits,
                        hitUniqueIds,
                        ref totalScanned,
                        ref textEligible,
                        ref textScanned,
                        ref textSkippedByCap,
                        ref textSkippedByCountCap,
                        ref textUnavailable,
                        ref resultLimitReached,
                        ref textCountLimitReached,
                        ct);
                }
                else if (assetsManager != null && assetsManager.assetsFileList.Count > 0)
                {
                    indexSource = GlobalSearchIndexSource.LoadedAssetsFiles;
                    ScanLoadedAssetsFiles(
                        assetsManager,
                        parsed,
                        query,
                        relationContext,
                        hashContext,
                        maxResults,
                        maxTextCount,
                        maxTextBytes,
                        hits,
                        hitUniqueIds,
                        ref totalScanned,
                        ref textEligible,
                        ref textScanned,
                        ref textSkippedByCap,
                        ref textSkippedByCountCap,
                        ref resultLimitReached,
                        ref textCountLimitReached,
                        ct);
                }
            }
            catch (OperationCanceledException) when (query.ReturnPartialOnCancellation)
            {
                wasCancelled = true;
            }
            finally
            {
                streamingSidecar?.Dispose();
            }

            sw.Stop();

            var isTruncated = resultLimitReached || textCountLimitReached;
            var coverage = BuildCoverage(
                indexSource,
                indexedAssetsCount,
                loadedAssetsCount,
                totalScanned,
                query.SearchTextAssetContents,
                maxResults,
                maxTextCount,
                maxTextBytes,
                textEligible,
                textScanned,
                textSkippedByCap,
                textSkippedByCountCap,
                textUnavailable,
                resultLimitReached,
                textCountLimitReached,
                wasCancelled);

            var summaryParts = new List<string>(4);
            if (wasCancelled)
            {
                summaryParts.Add($"Search cancelled after scanning {totalScanned:N0} asset(s) ({hits.Count:N0} partial match(es) in {sw.ElapsedMilliseconds:N0} ms)");
            }
            else
            {
                summaryParts.Add(isTruncated
                    ? $"Showing {hits.Count:N0} matches (truncated at limit {maxResults:N0}; scanned {totalScanned:N0} assets in {sw.ElapsedMilliseconds:N0} ms)"
                    : $"Found {hits.Count:N0} match(es) across {totalScanned:N0} asset(s) in {sw.ElapsedMilliseconds:N0} ms");
            }

            if (query.SearchTextAssetContents)
            {
                summaryParts.Add($"TextAssets examined: {textScanned:N0}");
                if (textSkippedByCap > 0)
                {
                    summaryParts.Add($"skipped > {FormatByteLimit(maxTextBytes)}: {textSkippedByCap:N0}");
                }
                if (textSkippedByCountCap > 0)
                {
                    summaryParts.Add($"not examined (count cap {maxTextCount:N0}): {textSkippedByCountCap:N0}");
                }
                if (textUnavailable > 0)
                {
                    summaryParts.Add($"unloaded/unavailable: {textUnavailable:N0}");
                }
            }

            return new GlobalSearchResult
            {
                Hits = hits,
                TotalScannedAssets = totalScanned,
                TextAssetsScanned = textScanned,
                TextAssetsSkippedBySizeCap = textSkippedByCap,
                IsTruncated = isTruncated,
                WasCancelled = wasCancelled,
                ElapsedMs = sw.ElapsedMilliseconds,
                Summary = string.Join(" • ", summaryParts),
                Coverage = coverage
            };
        }

        private static bool TryOpenValidatedSidecarSnapshot(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            string signature,
            out MmapProjectIndexSnapshot? snapshot)
        {
            snapshot = null;
            try
            {
                if (!sqliteCache.HasCompletedIndexForSignature(folderPath, signature))
                {
                    return false;
                }

                var idxPath = sqliteCache.GetIdxPath(folderPath);
                if (!MmapProjectIndexSidecar.TryOpenSnapshot(
                    idxPath,
                    signature,
                    SQLiteProjectIndexCache.SemanticSchemaVersion,
                    out var opened)
                    || opened == null)
                {
                    return false;
                }

                if (opened.FormatVersion >= 2)
                {
                    long dbCommitGeneration = 0L;
                    try
                    {
                        using var conn = sqliteCache.CreateReadConnection(folderPath);
                        dbCommitGeneration = SQLiteProjectIndexCache.ReadCommitGeneration(conn);
                    }
                    catch
                    {
                        opened.Dispose();
                        return false;
                    }

                    if (opened.CommitGeneration != dbCommitGeneration)
                    {
                        opened.Dispose();
                        return false;
                    }
                }

                snapshot = opened;
                return true;
            }
            catch
            {
                snapshot?.Dispose();
                snapshot = null;
                return false;
            }
        }

        private static void ScanSidecarSnapshot(
            MmapProjectIndexSnapshot snapshot,
            ParsedQuery parsed,
            GlobalSearchQuery query,
            RelationFilterContext? relationContext,
            int maxResults,
            List<GlobalSearchHit> hits,
            HashSet<string> hitUniqueIds,
            ref int totalScanned,
            ref bool resultLimitReached,
            CancellationToken ct)
        {
            var typeFilter = query.TypeFilter;
            byte[] fileAllowedBySourceIndex = Array.Empty<byte>();

            foreach (var rec in snapshot.EnumerateAssets(ct))
            {
                if ((totalScanned & 0x3FF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                totalScanned++;

                var assetType = (ClassIDType)rec.ClassId;
                if (!MatchesTypeConstraints(assetType, typeFilter, parsed))
                {
                    continue;
                }

                if (!MatchesPathIdConstraints(rec.PathId, parsed))
                {
                    continue;
                }

                if (!MatchesSizeConstraints(rec.ByteSize, parsed))
                {
                    continue;
                }

                var sourceIndex = rec.SourceFileIndex;
                if (sourceIndex >= 0)
                {
                    if (fileAllowedBySourceIndex.Length <= sourceIndex)
                    {
                        var newSize = Math.Max(sourceIndex + 1, Math.Max(64, fileAllowedBySourceIndex.Length * 2));
                        var resized = new byte[newSize];
                        fileAllowedBySourceIndex.CopyTo(resized, 0);
                        fileAllowedBySourceIndex = resized;
                    }

                    var cached = fileAllowedBySourceIndex[sourceIndex];
                    if (cached == 2)
                    {
                        continue;
                    }

                    if (cached == 0)
                    {
                        var allowed = MatchesFileConstraints(rec.SerializedFileName, rec.OriginalPath, parsed);
                        fileAllowedBySourceIndex[sourceIndex] = allowed ? (byte)1 : (byte)2;
                        if (!allowed)
                        {
                            continue;
                        }
                    }
                }
                else if (!MatchesFileConstraints(rec.SerializedFileName, rec.OriginalPath, parsed))
                {
                    continue;
                }

                if (!MatchesContainerConstraints(rec.Container, parsed))
                {
                    continue;
                }

                if (relationContext != null
                    && !relationContext.Matches(rec.UniqueId, rec.SerializedFileName, rec.OriginalPath, rec.PathId))
                {
                    continue;
                }

                var typeName = AssetItem.GetCachedTypeString(assetType);
                if (MatchesNegativeTerms(rec.Name, rec.Container, rec.SerializedFileName, typeName, parsed))
                {
                    continue;
                }

                if (!MatchesPositiveMetadata(rec.Name, rec.Container, rec.SerializedFileName, typeName, rec.PathId, parsed, out var matchReason))
                {
                    continue;
                }

                if (hits.Count >= maxResults)
                {
                    resultLimitReached = true;
                    return;
                }

                if (hitUniqueIds.Add(rec.UniqueId))
                {
                    var reason = ResolveMatchReason(string.Empty, string.Empty, parsed, matchReason);
                    var detail = BuildMetadataDetail(rec.Container, rec.PathId, rec.ByteSize);
                    hits.Add(new GlobalSearchHit
                    {
                        AssetUniqueId = rec.UniqueId,
                        Name = string.IsNullOrWhiteSpace(rec.Name) ? $"{typeName} ({rec.PathId})" : rec.Name,
                        AssetType = assetType,
                        TypeName = typeName,
                        Container = rec.Container,
                        SerializedFileName = rec.SerializedFileName,
                        OriginalPath = rec.OriginalPath,
                        PathId = rec.PathId,
                        ByteSize = rec.ByteSize,
                        MatchReason = reason,
                        Detail = detail
                    });
                }
            }
        }

        private static int CountLoadedAssets(AssetsManager? assetsManager)
        {
            if (assetsManager?.assetsFileList == null)
            {
                return 0;
            }

            var total = 0;
            for (var i = 0; i < assetsManager.assetsFileList.Count; i++)
            {
                var sf = assetsManager.assetsFileList[i];
                if (sf?.Objects != null)
                {
                    total += sf.Objects.Count;
                }
            }

            return total;
        }

        private static GlobalSearchCoverage BuildCoverage(
            GlobalSearchIndexSource indexSource,
            int indexedAssetsCount,
            int loadedAssetsCount,
            int totalScanned,
            bool searchTextAssetContents,
            int maxResults,
            int maxTextCount,
            long maxTextBytes,
            int textEligible,
            int textScanned,
            int textSkippedBySizeCap,
            int textSkippedByCountCap,
            int textUnavailable,
            bool resultLimitReached,
            bool textCountLimitReached,
            bool wasCancelled)
        {
            var status = wasCancelled
                ? GlobalSearchCoverageStatus.Cancelled
                : resultLimitReached
                    ? GlobalSearchCoverageStatus.PartialResultLimit
                    : (textCountLimitReached || textSkippedBySizeCap > 0 || textSkippedByCountCap > 0 || textUnavailable > 0)
                        ? GlobalSearchCoverageStatus.PartialTextContentLimits
                        : indexSource == GlobalSearchIndexSource.None
                            ? GlobalSearchCoverageStatus.Empty
                            : searchTextAssetContents
                                ? GlobalSearchCoverageStatus.CompleteWithTextContent
                                : GlobalSearchCoverageStatus.CompleteMetadataOnly;

            var sourceLabel = indexSource switch
            {
                GlobalSearchIndexSource.ProjectIndex => $"Indexed metadata ({indexedAssetsCount:N0} indexed, {loadedAssetsCount:N0} loaded in memory)",
                GlobalSearchIndexSource.SqliteCacheHydrated => $"SQLite index cache ({indexedAssetsCount:N0} indexed, {loadedAssetsCount:N0} loaded in memory)",
                GlobalSearchIndexSource.LoadedAssetsFiles => $"Loaded files only ({loadedAssetsCount:N0} loaded; no project index)",
                _ => "No project index or loaded files"
            };

            var examined = new List<string>(3);
            if (indexSource != GlobalSearchIndexSource.None)
            {
                examined.Add($"{sourceLabel} — scanned {totalScanned:N0} asset(s) (name, container, path, type, PathID, GUID)");
            }
            if (searchTextAssetContents)
            {
                examined.Add($"TextAsset UTF-8 bodies: {textScanned:N0} of {textEligible:N0} eligible examined (cap <= {FormatByteLimit(maxTextBytes)}, max {maxTextCount:N0} files)");
            }

            var notExamined = new List<string>(5);
            if (wasCancelled)
            {
                var remaining = Math.Max(0, Math.Max(indexedAssetsCount, loadedAssetsCount) - totalScanned);
                notExamined.Add($"Remaining project assets after cancellation (~{remaining:N0})");
            }
            if (resultLimitReached)
            {
                notExamined.Add($"Additional matches beyond result cap ({maxResults:N0})");
            }
            if (!searchTextAssetContents)
            {
                notExamined.Add("TextAsset contents (enable 'Search TextAsset contents' to scan bodies)");
            }
            else
            {
                if (textSkippedBySizeCap > 0)
                {
                    notExamined.Add($"{textSkippedBySizeCap:N0} TextAsset(s) exceeding {FormatByteLimit(maxTextBytes)} size cap");
                }
                if (textSkippedByCountCap > 0)
                {
                    notExamined.Add($"{textSkippedByCountCap:N0} TextAsset(s) beyond {maxTextCount:N0}-file content cap");
                }
                if (textUnavailable > 0)
                {
                    notExamined.Add($"{textUnavailable:N0} TextAsset(s) whose source files were unavailable on disk");
                }
            }
            notExamined.Add("MonoBehaviour serialized fields");
            notExamined.Add("Decompiled C# script bodies (use Script tab)");

            var badgeParts = new List<string>(4);
            var scopeStateLabel = status switch
            {
                GlobalSearchCoverageStatus.Cancelled => "Cancelled (Partial)",
                GlobalSearchCoverageStatus.PartialResultLimit => $"Partial (result cap {maxResults:N0})",
                GlobalSearchCoverageStatus.PartialTextContentLimits => "Partial (TextAsset limits)",
                GlobalSearchCoverageStatus.CompleteWithTextContent => "Complete (Metadata + TextAsset)",
                GlobalSearchCoverageStatus.CompleteMetadataOnly => "Metadata Only",
                _ => "No Scope"
            };
            badgeParts.Add($"Coverage: {scopeStateLabel}");
            if (indexedAssetsCount > 0)
            {
                badgeParts.Add($"Indexed: {indexedAssetsCount:N0}");
            }
            if (loadedAssetsCount > 0 || indexedAssetsCount == 0)
            {
                badgeParts.Add($"Loaded: {loadedAssetsCount:N0}");
            }
            if (searchTextAssetContents)
            {
                badgeParts.Add($"TextAssets examined: {textScanned:N0}/{textEligible:N0}");
            }

            var detailsSb = new StringBuilder();
            detailsSb.AppendLine($"Status: {scopeStateLabel}");
            detailsSb.AppendLine("Examined:");
            foreach (var item in examined)
            {
                detailsSb.AppendLine($"  • {item}");
            }
            detailsSb.AppendLine("Not examined:");
            foreach (var item in notExamined)
            {
                detailsSb.AppendLine($"  • {item}");
            }

            return new GlobalSearchCoverage
            {
                IndexSource = indexSource,
                Status = status,
                IndexedAssetsCount = indexedAssetsCount,
                LoadedAssetsCount = loadedAssetsCount,
                AssetsScannedCount = totalScanned,
                TextAssetContentSearchEnabled = searchTextAssetContents,
                TextAssetsEligibleCount = textEligible,
                TextAssetsExaminedCount = textScanned,
                TextAssetsSkippedBySizeCapCount = textSkippedBySizeCap,
                TextAssetsSkippedByCountCapCount = textSkippedByCountCap,
                TextAssetsUnavailableCount = textUnavailable,
                ResultLimitReached = resultLimitReached,
                TextAssetCountLimitReached = textCountLimitReached,
                WasCancelled = wasCancelled,
                ExaminedScopes = examined,
                NotExaminedScopes = notExamined,
                BadgeText = string.Join(" • ", badgeParts),
                DetailsText = detailsSb.ToString().TrimEnd()
            };
        }

        private readonly struct CompiledTerm
        {
            public readonly string Original;
            public readonly byte[] UpperAsciiBytes;
            public readonly bool IsAscii;

            public CompiledTerm(string original)
            {
                Original = original;
                bool isAscii = true;
                for (int i = 0; i < original.Length; i++)
                {
                    if (original[i] > 0x7F)
                    {
                        isAscii = false;
                        break;
                    }
                }

                IsAscii = isAscii;
                if (isAscii)
                {
                    var upper = new byte[original.Length];
                    for (int i = 0; i < original.Length; i++)
                    {
                        char c = original[i];
                        upper[i] = c >= 'a' && c <= 'z' ? (byte)(c - 32) : (byte)c;
                    }

                    UpperAsciiBytes = upper;
                }
                else
                {
                    UpperAsciiBytes = Array.Empty<byte>();
                }
            }
        }

        private static CompiledTerm[] CompileTerms(List<string> terms)
        {
            if (terms.Count == 0)
            {
                return Array.Empty<CompiledTerm>();
            }

            var compiled = new CompiledTerm[terms.Count];
            for (int i = 0; i < terms.Count; i++)
            {
                compiled[i] = new CompiledTerm(terms[i]);
            }

            return compiled;
        }

        private sealed class ArenaScanState
        {
            public readonly ParsedQuery Parsed;
            public readonly GlobalSearchQuery Query;
            public readonly RelationFilterContext? RelationContext;
            public readonly CompiledTerm[] PositiveTerms;
            public readonly CompiledTerm[] ExcludeTerms;
            public readonly CompiledTerm[] IncludeContainers;
            public readonly CompiledTerm[] ExcludeContainers;
            public readonly bool NeedDeferredCheck;
            public readonly bool HasRegex;
            public readonly bool CanSearchTextContent;
            public readonly int MaxResults;
            public readonly List<GlobalSearchHit> Hits;
            public readonly HashSet<string> HitUniqueIds;
            public readonly List<int>? CandidateTextIndices;
            public readonly List<int>? DeferredIndices;
            public byte[] FileAllowedByOriginId = Array.Empty<byte>();
            public int Start;
            public int End;
            public int TotalScanned;
            public bool ResultLimitReached;

            public ArenaScanState(
                ParsedQuery parsed,
                GlobalSearchQuery query,
                RelationFilterContext? relationContext,
                bool needDeferredCheck,
                bool canSearchTextContent,
                int maxResults,
                List<GlobalSearchHit> hits,
                HashSet<string> hitUniqueIds,
                List<int>? candidateTextIndices,
                List<int>? deferredIndices)
            {
                Parsed = parsed;
                Query = query;
                RelationContext = relationContext;
                PositiveTerms = CompileTerms(parsed.PositiveTerms);
                ExcludeTerms = CompileTerms(parsed.ExcludeTerms);
                IncludeContainers = CompileTerms(parsed.IncludeContainers);
                ExcludeContainers = CompileTerms(parsed.ExcludeContainers);
                NeedDeferredCheck = needDeferredCheck;
                HasRegex = parsed.PositiveRegexes.Count > 0 || parsed.ExcludeRegexes.Count > 0;
                CanSearchTextContent = canSearchTextContent;
                MaxResults = maxResults;
                Hits = hits;
                HitUniqueIds = hitUniqueIds;
                CandidateTextIndices = candidateTextIndices;
                DeferredIndices = deferredIndices;
            }
        }

        private static bool MatchesContainerConstraintsView(
            in AssetIndexArena.ArenaReadView view,
            int index,
            CompiledTerm[] includeContainers,
            CompiledTerm[] excludeContainers)
        {
            for (var i = 0; i < includeContainers.Length; i++)
            {
                ref readonly var term = ref includeContainers[i];
                if (!view.ContainerContainsOrdinalIgnoreCase(index, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii))
                {
                    return false;
                }
            }

            for (var i = 0; i < excludeContainers.Length; i++)
            {
                ref readonly var term = ref excludeContainers[i];
                if (view.ContainerContainsOrdinalIgnoreCase(index, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchesNegativeTermsView(
            in AssetIndexArena.ArenaReadView view,
            int index,
            string sfName,
            string typeName,
            CompiledTerm[] excludeTerms)
        {
            for (var i = 0; i < excludeTerms.Length; i++)
            {
                ref readonly var term = ref excludeTerms[i];
                if (sfName.Contains(term.Original, StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains(term.Original, StringComparison.OrdinalIgnoreCase)
                    || view.NameContainsOrdinalIgnoreCase(index, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii)
                    || view.ContainerContainsOrdinalIgnoreCase(index, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesPositiveTermsView(
            in AssetIndexArena.ArenaReadView view,
            int index,
            string sfName,
            string typeName,
            long pathId,
            CompiledTerm[] positiveTerms,
            out string matchReason)
        {
            matchReason = "Filter";
            if (positiveTerms.Length == 0)
            {
                return true;
            }

            Span<char> pathIdBuf = stackalloc char[32];
            int pathIdLen = -1;

            for (var i = 0; i < positiveTerms.Length; i++)
            {
                ref readonly var term = ref positiveTerms[i];
                if (view.NameContainsOrdinalIgnoreCase(index, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii))
                {
                    matchReason = "Name";
                    continue;
                }

                if (view.ContainerContainsOrdinalIgnoreCase(index, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii))
                {
                    matchReason = "Container";
                    continue;
                }

                if (sfName.Contains(term.Original, StringComparison.OrdinalIgnoreCase))
                {
                    matchReason = "SourceFile";
                    continue;
                }

                if (typeName.Contains(term.Original, StringComparison.OrdinalIgnoreCase))
                {
                    matchReason = "Type";
                    continue;
                }

                if (pathIdLen < 0)
                {
                    pathId.TryFormat(pathIdBuf, out pathIdLen, default, CultureInfo.InvariantCulture);
                }

                if (pathIdLen > 0 && pathIdBuf.Slice(0, pathIdLen).Contains(term.Original.AsSpan(), StringComparison.Ordinal))
                {
                    matchReason = "PathID";
                    continue;
                }

                return false;
            }

            return true;
        }

        private static bool MatchesRelationContextView(
            in AssetIndexArena.ArenaReadView view,
            int index,
            RelationFilterContext relationContext,
            string sfName,
            string origPath,
            long pathId)
        {
            Span<byte> uidUtf8Buf = stackalloc byte[256];
            if (view.TryFormatUniqueIdUtf8(index, uidUtf8Buf, out int utf8Len))
            {
                ReadOnlySpan<byte> uidUtf8 = uidUtf8Buf.Slice(0, utf8Len);
                Span<char> uidCharBuf = stackalloc char[256];
                if (Encoding.UTF8.TryGetChars(uidUtf8, uidCharBuf, out int charLen))
                {
                    return relationContext.MatchesSpan(uidCharBuf.Slice(0, charLen), sfName, origPath, pathId);
                }
            }

            return relationContext.Matches(view.GetUniqueId(index), sfName, origPath, pathId);
        }

        private static void ScanArena(
            ProjectIndex projectIndex,
            AssetsManager? assetsManager,
            ParsedQuery parsed,
            GlobalSearchQuery query,
            RelationFilterContext? relationContext,
            HashLookupContext? hashContext,
            int maxResults,
            int maxTextCount,
            long maxTextBytes,
            Func<AssetHandle, byte[]?>? textContentOverride,
            List<GlobalSearchHit> hits,
            HashSet<string> hitUniqueIds,
            ref int totalScanned,
            ref int textEligible,
            ref int textScanned,
            ref int textSkippedByCap,
            ref int textSkippedByCountCap,
            ref int textUnavailable,
            ref bool resultLimitReached,
            ref bool textCountLimitReached,
            CancellationToken ct)
        {
            var arena = projectIndex.Arena;
            var count = arena.Count;
            var canSearchTextContent = query.SearchTextAssetContents
                && (parsed.PositiveTerms.Count > 0 || parsed.PositiveRegexes.Count > 0);
            var candidateTextIndices = canSearchTextContent ? new List<int>(Math.Min(maxTextCount, 64)) : null;
            var needDeferredCheck = hashContext != null || parsed.IncludeGuids.Count > 0;
            var deferredIndices = needDeferredCheck ? new List<int>(64) : null;

            const int chunkSize = 4096;
            var state = new ArenaScanState(
                parsed,
                query,
                relationContext,
                needDeferredCheck,
                canSearchTextContent,
                maxResults,
                hits,
                hitUniqueIds,
                candidateTextIndices,
                deferredIndices);

            for (var start = 0; start < count && !state.ResultLimitReached; start += chunkSize)
            {
                ct.ThrowIfCancellationRequested();
                state.Start = start;
                state.End = Math.Min(count, start + chunkSize);

                arena.ExecuteReadLocked(state, static (view, s) =>
                {
                    var originCount = view.OriginCount;
                    if (s.FileAllowedByOriginId.Length <= originCount)
                    {
                        var resized = new byte[originCount + 1];
                        s.FileAllowedByOriginId.CopyTo(resized, 0);
                        s.FileAllowedByOriginId = resized;
                    }

                    var allowedOrigins = s.FileAllowedByOriginId;
                    var parsedQ = s.Parsed;
                    var typeFilter = s.Query.TypeFilter;
                    var includeContainers = s.IncludeContainers;
                    var excludeContainers = s.ExcludeContainers;
                    var positiveTerms = s.PositiveTerms;
                    var excludeTerms = s.ExcludeTerms;
                    var hasRegex = s.HasRegex;
                    var relCtx = s.RelationContext;
                    var needDeferred = s.NeedDeferredCheck;

                    for (var i = s.Start; i < s.End; i++)
                    {
                        s.TotalScanned++;

                        var assetType = view.GetType(i);
                        if (!MatchesTypeConstraints(assetType, typeFilter, parsedQ))
                        {
                            continue;
                        }

                        var pathId = view.GetPathId(i);
                        if (!MatchesPathIdConstraints(pathId, parsedQ))
                        {
                            continue;
                        }

                        var byteSize = view.GetByteSize(i);
                        if (!MatchesSizeConstraints(byteSize, parsedQ))
                        {
                            continue;
                        }

                        var originId = view.GetOriginId(i);
                        SourceOriginRecord origin;
                        if ((uint)originId < (uint)allowedOrigins.Length)
                        {
                            var cached = allowedOrigins[originId];
                            if (cached == 2)
                            {
                                continue;
                            }

                            origin = view.GetOriginById(originId);
                            if (cached == 0)
                            {
                                bool allowed = MatchesFileConstraints(origin.SerializedFileName, origin.OriginalPath, parsedQ);
                                allowedOrigins[originId] = allowed ? (byte)1 : (byte)2;
                                if (!allowed)
                                {
                                    continue;
                                }
                            }
                        }
                        else
                        {
                            origin = view.GetOrigin(i);
                            if (!MatchesFileConstraints(origin.SerializedFileName, origin.OriginalPath, parsedQ))
                            {
                                continue;
                            }
                        }

                        if (!MatchesContainerConstraintsView(in view, i, includeContainers, excludeContainers))
                        {
                            continue;
                        }

                        var sfName = origin.SerializedFileName;
                        var origPath = origin.OriginalPath;

                        if (relCtx != null && !MatchesRelationContextView(in view, i, relCtx, sfName, origPath, pathId))
                        {
                            continue;
                        }

                        var typeName = AssetItem.GetCachedTypeString(assetType);
                        if (excludeTerms.Length > 0 && MatchesNegativeTermsView(in view, i, sfName, typeName, excludeTerms))
                        {
                            continue;
                        }

                        string? name = null;
                        string? container = null;
                        if (hasRegex && parsedQ.ExcludeRegexes.Count > 0)
                        {
                            name = view.GetName(i);
                            container = view.GetContainer(i);
                            if (MatchesNegativeTerms(name, container, sfName, typeName, parsedQ))
                            {
                                continue;
                            }
                        }

                        if (needDeferred)
                        {
                            s.DeferredIndices!.Add(i);
                            continue;
                        }

                        string matchReason = "Filter";
                        bool matchedPositive;
                        if (positiveTerms.Length > 0)
                        {
                            matchedPositive = MatchesPositiveTermsView(in view, i, sfName, typeName, pathId, positiveTerms, out matchReason);
                        }
                        else
                        {
                            matchedPositive = true;
                        }

                        if (matchedPositive && parsedQ.PositiveRegexes.Count > 0)
                        {
                            name ??= view.GetName(i);
                            container ??= view.GetContainer(i);
                            matchedPositive = MatchesPositiveMetadata(name, container, sfName, typeName, pathId, parsedQ, out matchReason);
                        }

                        if (matchedPositive)
                        {
                            if (s.Hits.Count >= s.MaxResults)
                            {
                                s.ResultLimitReached = true;
                                return;
                            }

                            var uid = view.GetUniqueId(i);
                            if (s.HitUniqueIds.Add(uid))
                            {
                                name ??= view.GetName(i);
                                container ??= view.GetContainer(i);
                                var reason = ResolveMatchReason(string.Empty, string.Empty, parsedQ, matchReason);
                                var detail = BuildMetadataDetail(container, pathId, byteSize);

                                s.Hits.Add(new GlobalSearchHit
                                {
                                    AssetUniqueId = uid,
                                    Name = string.IsNullOrWhiteSpace(name) ? $"{typeName} ({pathId})" : name,
                                    AssetType = assetType,
                                    TypeName = typeName,
                                    Container = container,
                                    SerializedFileName = sfName,
                                    OriginalPath = origPath,
                                    PathId = pathId,
                                    ByteSize = byteSize,
                                    MatchReason = reason,
                                    Detail = detail
                                });
                            }
                        }
                        else if (s.CandidateTextIndices != null && assetType == ClassIDType.TextAsset)
                        {
                            s.CandidateTextIndices.Add(i);
                        }
                    }
                });

                if (deferredIndices != null && deferredIndices.Count > 0)
                {
                    for (var d = 0; d < deferredIndices.Count; d++)
                    {
                        if ((d & 0xFF) == 0)
                        {
                            ct.ThrowIfCancellationRequested();
                        }

                        var idx = deferredIndices[d];
                        var assetType = arena.GetType(idx);
                        var pathId = arena.GetPathId(idx);
                        var byteSize = arena.GetByteSize(idx);
                        var origin = arena.GetOrigin(idx);
                        var sfName = origin.SerializedFileName;
                        var origPath = origin.OriginalPath;
                        var container = arena.GetContainer(idx);
                        var uid = arena.GetUniqueId(idx);
                        var name = arena.GetName(idx);
                        var typeName = AssetItem.GetCachedTypeString(assetType);

                        var hashDetail = string.Empty;
                        if (hashContext != null)
                        {
                            var sfForHash = arena.GetSourceFile(idx);
                            var realObjForHash = arena.GetRealObject(idx);
                            if (!hashContext.Matches(uid, sfName, origPath, pathId, origin.SourceHash, sfForHash, realObjForHash, assetsManager, parsed, ct, out hashDetail))
                            {
                                continue;
                            }
                        }

                        var guidDetail = string.Empty;
                        if (parsed.IncludeGuids.Count > 0)
                        {
                            var realObjForGuid = assetType == ClassIDType.MonoScript ? arena.GetRealObject(idx) : null;
                            if (!MatchesAnyGuid(parsed.IncludeGuids, assetType, typeName, sfName, pathId, name, container, realObjForGuid, out guidDetail))
                            {
                                continue;
                            }
                        }

                        if (MatchesPositiveMetadata(name, container, sfName, typeName, pathId, parsed, out var matchReason))
                        {
                            if (hits.Count >= maxResults)
                            {
                                state.ResultLimitReached = true;
                                break;
                            }

                            if (hitUniqueIds.Add(uid))
                            {
                                var reason = ResolveMatchReason(guidDetail, hashDetail, parsed, matchReason);
                                var detail = !string.IsNullOrEmpty(guidDetail)
                                    ? guidDetail
                                    : (!string.IsNullOrEmpty(hashDetail)
                                        ? hashDetail
                                        : BuildMetadataDetail(container, pathId, byteSize));

                                hits.Add(new GlobalSearchHit
                                {
                                    AssetUniqueId = uid,
                                    Name = string.IsNullOrWhiteSpace(name) ? $"{typeName} ({pathId})" : name,
                                    AssetType = assetType,
                                    TypeName = typeName,
                                    Container = container,
                                    SerializedFileName = sfName,
                                    OriginalPath = origPath,
                                    PathId = pathId,
                                    ByteSize = byteSize,
                                    MatchReason = reason,
                                    Detail = detail
                                });
                            }
                        }
                        else if (candidateTextIndices != null
                            && assetType == ClassIDType.TextAsset
                            && parsed.IncludeGuids.Count == 0)
                        {
                            candidateTextIndices.Add(idx);
                        }
                    }

                    deferredIndices.Clear();
                }
            }

            totalScanned += state.TotalScanned;
            if (state.ResultLimitReached)
            {
                resultLimitReached = true;
            }

            // Pass 2: Bounded TextAsset content search (never OOMs, strictly capped by size and count).
            if (candidateTextIndices != null && candidateTextIndices.Count > 0)
            {
                textEligible = candidateTextIndices.Count;
                if (hits.Count < maxResults)
                {
                    var attemptedLazyLoadPaths = new HashSet<string>(
                        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

                    for (var c = 0; c < candidateTextIndices.Count; c++)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (hits.Count >= maxResults)
                        {
                            resultLimitReached = true;
                            break;
                        }

                        if (textScanned >= maxTextCount)
                        {
                            textCountLimitReached = true;
                            textSkippedByCountCap = candidateTextIndices.Count - c;
                            break;
                        }

                        var idx = candidateTextIndices[c];
                        var byteSize = arena.GetByteSize(idx);
                        if (byteSize > maxTextBytes)
                        {
                            textSkippedByCap++;
                            continue;
                        }

                        var bytes = TryReadTextAssetBytesFromArena(projectIndex, idx, assetsManager, textContentOverride, attemptedLazyLoadPaths);
                        if (bytes == null)
                        {
                            textUnavailable++;
                            continue;
                        }

                        if (bytes.LongLength > maxTextBytes)
                        {
                            textSkippedByCap++;
                            continue;
                        }

                        textScanned++;
                        if (bytes.Length == 0)
                        {
                            continue;
                        }

                        if (TryMatchTextContent(bytes, parsed, out var byteOffset, out var snippet))
                        {
                            var uid = arena.GetUniqueId(idx);
                            if (!hitUniqueIds.Add(uid))
                            {
                                continue;
                            }

                            var origin = arena.GetOrigin(idx);
                            var name = arena.GetName(idx);
                            var pathId = arena.GetPathId(idx);
                            var typeName = AssetItem.GetCachedTypeString(ClassIDType.TextAsset);
                            hits.Add(new GlobalSearchHit
                            {
                                AssetUniqueId = uid,
                                Name = string.IsNullOrWhiteSpace(name) ? $"TextAsset ({pathId})" : name,
                                AssetType = ClassIDType.TextAsset,
                                TypeName = typeName,
                                Container = arena.GetContainer(idx),
                                SerializedFileName = origin.SerializedFileName,
                                OriginalPath = origin.OriginalPath,
                                PathId = pathId,
                                ByteSize = byteSize > 0 ? byteSize : bytes.LongLength,
                                MatchReason = "TextAsset Content",
                                Detail = snippet,
                                MatchByteOffset = byteOffset
                            });
                        }
                    }
                }
            }
        }

        private static void ScanLoadedAssetsFiles(
            AssetsManager assetsManager,
            ParsedQuery parsed,
            GlobalSearchQuery query,
            RelationFilterContext? relationContext,
            HashLookupContext? hashContext,
            int maxResults,
            int maxTextCount,
            long maxTextBytes,
            List<GlobalSearchHit> hits,
            HashSet<string> hitUniqueIds,
            ref int totalScanned,
            ref int textEligible,
            ref int textScanned,
            ref int textSkippedByCap,
            ref int textSkippedByCountCap,
            ref bool resultLimitReached,
            ref bool textCountLimitReached,
            CancellationToken ct)
        {
            var canSearchTextContent = query.SearchTextAssetContents
                && (parsed.PositiveTerms.Count > 0 || parsed.PositiveRegexes.Count > 0);
            var files = assetsManager.assetsFileList;

            for (var f = 0; f < files.Count; f++)
            {
                var sf = files[f];
                if (sf?.Objects == null)
                {
                    continue;
                }

                var sfName = sf.fileName ?? string.Empty;
                var origPath = sf.originalPath ?? string.Empty;
                if (!MatchesFileConstraints(sfName, origPath, parsed))
                {
                    continue;
                }

                var containersByPathId = BuildLoadedContainerMap(sf);
                var objectsSnapshot = sf.SnapshotObjects();
                for (var i = 0; i < objectsSnapshot.Length; i++)
                {
                    if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                    var obj = objectsSnapshot[i];
                    if (obj == null) continue;

                    totalScanned++;
                    var assetType = obj.type;
                    if (!MatchesTypeConstraints(assetType, query.TypeFilter, parsed))
                    {
                        continue;
                    }

                    var pathId = obj.m_PathID;
                    if (!MatchesPathIdConstraints(pathId, parsed))
                    {
                        continue;
                    }

                    if (!MatchesSizeConstraints(obj.byteSize, parsed))
                    {
                        continue;
                    }

                    containersByPathId.TryGetValue(pathId, out var container);
                    container ??= string.Empty;
                    if (!MatchesContainerConstraints(container, parsed))
                    {
                        continue;
                    }

                    var uid = AssetHandle.BuildUniqueID(sf, pathId);
                    if (relationContext != null && !relationContext.Matches(uid, sfName, origPath, pathId))
                    {
                        continue;
                    }

                    var name = obj is NamedObject named ? (named.m_Name ?? string.Empty) : string.Empty;
                    var typeName = AssetItem.GetCachedTypeString(assetType);
                    if (MatchesNegativeTerms(name, container, sfName, typeName, parsed))
                    {
                        continue;
                    }

                    var hashDetail = string.Empty;
                    if (hashContext != null)
                    {
                        if (!hashContext.Matches(uid, sfName, origPath, pathId, string.Empty, sf, obj, assetsManager, parsed, ct, out hashDetail))
                        {
                            continue;
                        }
                    }

                    var guidDetail = string.Empty;
                    if (parsed.IncludeGuids.Count > 0)
                    {
                        if (!MatchesAnyGuid(parsed.IncludeGuids, assetType, typeName, sfName, pathId, name, container, obj, out guidDetail))
                        {
                            continue;
                        }
                    }

                    if (MatchesPositiveMetadata(name, container, sfName, typeName, pathId, parsed, out var matchReason))
                    {
                        if (hits.Count >= maxResults)
                        {
                            resultLimitReached = true;
                            return;
                        }

                        if (hitUniqueIds.Add(uid))
                        {
                            var reason = ResolveMatchReason(guidDetail, hashDetail, parsed, matchReason);
                            var detail = !string.IsNullOrEmpty(guidDetail)
                                ? guidDetail
                                : (!string.IsNullOrEmpty(hashDetail)
                                    ? hashDetail
                                    : BuildMetadataDetail(container, pathId, obj.byteSize));

                            hits.Add(new GlobalSearchHit
                            {
                                AssetUniqueId = uid,
                                Name = string.IsNullOrWhiteSpace(name) ? $"{typeName} ({pathId})" : name,
                                AssetType = assetType,
                                TypeName = typeName,
                                Container = container,
                                SerializedFileName = sfName,
                                OriginalPath = origPath,
                                PathId = pathId,
                                ByteSize = obj.byteSize,
                                MatchReason = reason,
                                Detail = detail
                            });
                        }
                    }
                    else if (canSearchTextContent && obj is TextAsset textAsset && parsed.IncludeGuids.Count == 0)
                    {
                        textEligible++;
                        var bytes = textAsset.m_Script;
                        if (bytes == null) continue;
                        if (bytes.LongLength > maxTextBytes)
                        {
                            textSkippedByCap++;
                            continue;
                        }

                        if (textScanned >= maxTextCount)
                        {
                            textCountLimitReached = true;
                            textSkippedByCountCap++;
                            continue;
                        }

                        textScanned++;
                        if (bytes.Length > 0 && TryMatchTextContent(bytes, parsed, out var byteOffset, out var snippet))
                        {
                            if (hits.Count >= maxResults)
                            {
                                resultLimitReached = true;
                                return;
                            }

                            if (hitUniqueIds.Add(uid))
                            {
                                hits.Add(new GlobalSearchHit
                                {
                                    AssetUniqueId = uid,
                                    Name = string.IsNullOrWhiteSpace(name) ? $"TextAsset ({pathId})" : name,
                                    AssetType = ClassIDType.TextAsset,
                                    TypeName = typeName,
                                    Container = container,
                                    SerializedFileName = sfName,
                                    OriginalPath = origPath,
                                    PathId = pathId,
                                    ByteSize = bytes.LongLength,
                                    MatchReason = "TextAsset Content",
                                    Detail = snippet,
                                    MatchByteOffset = byteOffset
                                });
                            }
                        }
                    }
                }
            }
        }

        private static byte[]? TryReadTextAssetBytesFromArena(
            ProjectIndex projectIndex,
            int arenaIndex,
            AssetsManager? assetsManager,
            Func<AssetHandle, byte[]?>? textContentOverride,
            HashSet<string>? attemptedLazyLoadPaths)
        {
            var arena = projectIndex.Arena;
            if (arena.GetRealObject(arenaIndex) is TextAsset materialized)
            {
                return materialized.m_Script;
            }

            if (textContentOverride != null)
            {
                var handle = projectIndex.MaterializeHandle(arenaIndex);
                return textContentOverride(handle);
            }

            if (assetsManager == null)
            {
                return null;
            }

            var sf = arena.GetSourceFile(arenaIndex);
            if (sf == null)
            {
                var origin = arena.GetOrigin(arenaIndex);
                if (!assetsManager.TryFindSerializedFile(origin.SerializedFileName, origin.OriginalPath, out sf) || sf == null)
                {
                    // In Lazy Mode / hydrated SQLite cache, the source file may not be loaded into assetsFileList yet.
                    // Load it on demand (bounded per unique disk path and capped by MaxTextAssetsScanned).
                    if (!string.IsNullOrWhiteSpace(origin.OriginalPath)
                        && System.IO.File.Exists(origin.OriginalPath)
                        && (attemptedLazyLoadPaths == null || attemptedLazyLoadPaths.Add(origin.OriginalPath)))
                    {
                        try
                        {
                            assetsManager.LoadFilesForPreview(origin.OriginalPath);
                        }
                        catch
                        {
                        }
                    }

                    if (!assetsManager.TryFindSerializedFile(origin.SerializedFileName, origin.OriginalPath, out sf) || sf == null)
                    {
                        return null;
                    }
                }
            }

            var pathId = arena.GetPathId(arenaIndex);
            if (sf.TryGetObject(pathId, out var existingObj) && existingObj is TextAsset existingText)
            {
                return existingText.m_Script;
            }

            var matHandle = projectIndex.MaterializeHandle(arenaIndex);
            if (matHandle.SourceFile == null)
            {
                matHandle.SourceFile = sf;
            }

            return assetsManager.ResolveHandle(matHandle) is TextAsset resolved ? resolved.m_Script : null;
        }

        private static bool TryMatchTextContent(
            byte[] scriptBytes,
            ParsedQuery parsed,
            out long matchByteOffset,
            out string snippet)
        {
            matchByteOffset = -1;
            snippet = string.Empty;

            var text = DecodeTextBestEffort(scriptBytes);
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            // Respect negative exclusions against content too.
            for (var i = 0; i < parsed.ExcludeTerms.Count; i++)
            {
                if (text.Contains(parsed.ExcludeTerms[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            for (var i = 0; i < parsed.ExcludeRegexes.Count; i++)
            {
                if (IsRegexMatchSafe(parsed.ExcludeRegexes[i], text))
                {
                    return false;
                }
            }

            var firstMatchCharIndex = -1;

            for (var i = 0; i < parsed.PositiveTerms.Count; i++)
            {
                var idx = text.IndexOf(parsed.PositiveTerms[i], StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    return false;
                }

                if (firstMatchCharIndex < 0 || idx < firstMatchCharIndex)
                {
                    firstMatchCharIndex = idx;
                }
            }

            for (var i = 0; i < parsed.PositiveRegexes.Count; i++)
            {
                if (!TryRegexMatchSafe(parsed.PositiveRegexes[i], text, out var match) || !match.Success)
                {
                    return false;
                }

                if (firstMatchCharIndex < 0 || match.Index < firstMatchCharIndex)
                {
                    firstMatchCharIndex = match.Index;
                }
            }

            if (firstMatchCharIndex < 0)
            {
                return false;
            }

            matchByteOffset = Encoding.UTF8.GetByteCount(text.AsSpan(0, firstMatchCharIndex));
            snippet = ExtractLineSnippet(text, firstMatchCharIndex, matchByteOffset);
            return true;
        }

        private static string DecodeTextBestEffort(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }

            return Encoding.UTF8.GetString(bytes);
        }

        private static string ExtractLineSnippet(string text, int charIndex, long byteOffset)
        {
            var lineNumber = 1;
            var lineStart = 0;
            for (var i = 0; i < charIndex && i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    lineNumber++;
                    lineStart = i + 1;
                }
            }

            var lineEnd = text.IndexOf('\n', charIndex);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
            }

            if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
            {
                lineEnd--;
            }

            const int maxSnippetChars = 120;
            var sliceStart = lineStart;
            var sliceLen = lineEnd - lineStart;
            var prefix = string.Empty;
            var suffix = string.Empty;

            if (sliceLen > maxSnippetChars)
            {
                sliceStart = Math.Max(lineStart, charIndex - 40);
                var maxEnd = Math.Min(lineEnd, sliceStart + maxSnippetChars);
                sliceLen = maxEnd - sliceStart;
                if (sliceStart > lineStart) prefix = "...";
                if (maxEnd < lineEnd) suffix = "...";
            }

            var rawLine = text.Substring(sliceStart, Math.Max(0, sliceLen)).Replace('\t', ' ').Trim();
            return $"Line {lineNumber} (offset {byteOffset:N0} B): {prefix}{rawLine}{suffix}";
        }

        private static bool MatchesTypeConstraints(ClassIDType assetType, ClassIDType? explicitFilter, ParsedQuery parsed)
        {
            if (explicitFilter.HasValue && assetType != explicitFilter.Value)
            {
                return false;
            }

            if (parsed.IncludeTypes.Count > 0 && !parsed.IncludeTypes.Contains(assetType))
            {
                return false;
            }

            if (parsed.ExcludeTypes.Count > 0 && parsed.ExcludeTypes.Contains(assetType))
            {
                return false;
            }

            return true;
        }

        private static bool MatchesPathIdConstraints(long pathId, ParsedQuery parsed)
        {
            if (parsed.HasInvalidPathIdFilter)
            {
                return false;
            }

            if (parsed.IncludePathIds.Count > 0 && !parsed.IncludePathIds.Contains(pathId))
            {
                return false;
            }

            if (parsed.ExcludePathIds.Count > 0 && parsed.ExcludePathIds.Contains(pathId))
            {
                return false;
            }

            return true;
        }

        private static bool MatchesFileConstraints(string sfName, string origPath, ParsedQuery parsed)
        {
            for (var i = 0; i < parsed.IncludeFiles.Count; i++)
            {
                var term = parsed.IncludeFiles[i];
                if (!sfName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    && !origPath.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            for (var i = 0; i < parsed.ExcludeFiles.Count; i++)
            {
                var term = parsed.ExcludeFiles[i];
                if (sfName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || origPath.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchesNegativeTerms(string name, string container, string sfName, string typeName, ParsedQuery parsed)
        {
            for (var i = 0; i < parsed.ExcludeTerms.Count; i++)
            {
                var term = parsed.ExcludeTerms[i];
                if (name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || container.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || sfName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || typeName.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            for (var i = 0; i < parsed.ExcludeRegexes.Count; i++)
            {
                var rx = parsed.ExcludeRegexes[i];
                if (IsRegexMatchSafe(rx, name)
                    || IsRegexMatchSafe(rx, container)
                    || IsRegexMatchSafe(rx, sfName)
                    || IsRegexMatchSafe(rx, typeName))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesPositiveMetadata(
            string name,
            string container,
            string sfName,
            string typeName,
            long pathId,
            ParsedQuery parsed,
            out string matchReason)
        {
            matchReason = "Filter";
            if (parsed.PositiveTerms.Count == 0 && parsed.PositiveRegexes.Count == 0)
            {
                return true;
            }

            string? pathIdText = null;
            for (var i = 0; i < parsed.PositiveTerms.Count; i++)
            {
                var term = parsed.PositiveTerms[i];
                if (name.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matchReason = "Name";
                    continue;
                }
                if (container.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matchReason = "Container";
                    continue;
                }
                if (sfName.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matchReason = "SourceFile";
                    continue;
                }
                if (typeName.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matchReason = "Type";
                    continue;
                }

                pathIdText ??= pathId.ToString(CultureInfo.InvariantCulture);
                if (pathIdText.Contains(term, StringComparison.Ordinal))
                {
                    matchReason = "PathID";
                    continue;
                }

                return false;
            }

            for (var i = 0; i < parsed.PositiveRegexes.Count; i++)
            {
                var rx = parsed.PositiveRegexes[i];
                if (IsRegexMatchSafe(rx, name))
                {
                    matchReason = "Name (Regex)";
                    continue;
                }
                if (IsRegexMatchSafe(rx, container))
                {
                    matchReason = "Container (Regex)";
                    continue;
                }
                if (IsRegexMatchSafe(rx, sfName))
                {
                    matchReason = "SourceFile (Regex)";
                    continue;
                }
                if (IsRegexMatchSafe(rx, typeName))
                {
                    matchReason = "Type (Regex)";
                    continue;
                }

                pathIdText ??= pathId.ToString(CultureInfo.InvariantCulture);
                if (IsRegexMatchSafe(rx, pathIdText))
                {
                    matchReason = "PathID (Regex)";
                    continue;
                }

                return false;
            }

            return true;
        }

        private static bool MatchesAnyGuid(
            IReadOnlyList<string> normalizedGuidQueries,
            ClassIDType assetType,
            string typeName,
            string sfName,
            long pathId,
            string name,
            string container,
            AssetStudio.Object? realObject,
            out string detail)
        {
            detail = string.Empty;

            // Compute deterministic UnityProjectGuidUtility candidates (both with null fallback and with name/sanitized fallback).
            var guidNoFallback = UnityProjectGuidUtility.ComputeAssetGuid(typeName, sfName, pathId, fallbackKey: null);
            var guidWithName = !string.IsNullOrWhiteSpace(name)
                ? UnityProjectGuidUtility.ComputeAssetGuid(typeName, sfName, pathId, name)
                : string.Empty;
            var sanitizedName = !string.IsNullOrWhiteSpace(name)
                ? UnityProjectExporterService.SanitizeFileName(name, typeName)
                : string.Empty;
            var guidWithSanitized = !string.IsNullOrEmpty(sanitizedName) && !string.Equals(sanitizedName, name, StringComparison.Ordinal)
                ? UnityProjectGuidUtility.ComputeAssetGuid(typeName, sfName, pathId, sanitizedName)
                : string.Empty;

            var scriptGuid = string.Empty;
            if (assetType == ClassIDType.MonoScript && realObject is MonoScript ms)
            {
                scriptGuid = UnityProjectGuidUtility.ComputeScriptGuid(ms.m_AssemblyName, ms.m_Namespace, ms.m_ClassName);
            }

            for (var i = 0; i < normalizedGuidQueries.Count; i++)
            {
                var q = normalizedGuidQueries[i];
                if (guidNoFallback.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"Asset GUID: {guidNoFallback}";
                    return true;
                }
                if (!string.IsNullOrEmpty(guidWithName) && guidWithName.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"Asset GUID: {guidWithName}";
                    return true;
                }
                if (!string.IsNullOrEmpty(guidWithSanitized) && guidWithSanitized.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"Asset GUID: {guidWithSanitized}";
                    return true;
                }
                if (!string.IsNullOrEmpty(scriptGuid) && scriptGuid.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"Script GUID: {scriptGuid}";
                    return true;
                }
                if (!string.IsNullOrEmpty(container) && container.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"Container GUID match: {q}";
                    return true;
                }
            }

            return false;
        }

        private static bool TryParseQuery(GlobalSearchQuery query, out ParsedQuery parsed, out string? errorMessage)
        {
            parsed = new ParsedQuery();
            errorMessage = null;

            var tokens = Tokenize(query.QueryText ?? string.Empty);
            for (var i = 0; i < tokens.Count; i++)
            {
                var raw = tokens[i];
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var isNegated = raw.Length > 1 && raw[0] == '-';
                var token = isNegated ? raw.Substring(1) : raw;
                if (string.IsNullOrWhiteSpace(token))
                {
                    continue;
                }

                var colonIdx = token.IndexOf(':');
                if (colonIdx > 0 && colonIdx + 1 < token.Length)
                {
                    var key = token.Substring(0, colonIdx);
                    var value = Unquote(token.Substring(colonIdx + 1));

                    if (key.Equals("pathid", StringComparison.OrdinalIgnoreCase))
                    {
                        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                        {
                            if (isNegated) parsed.ExcludePathIds.Add(pid);
                            else parsed.IncludePathIds.Add(pid);
                        }
                        else if (!isNegated)
                        {
                            parsed.HasInvalidPathIdFilter = true;
                        }
                        continue;
                    }

                    if (key.Equals("guid", StringComparison.OrdinalIgnoreCase))
                    {
                        var cleanGuid = value.Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(cleanGuid) && !isNegated)
                        {
                            parsed.IncludeGuids.Add(cleanGuid);
                        }
                        continue;
                    }

                    if (key.Equals("type", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseClassIdType(value, out var classType))
                        {
                            if (isNegated) parsed.ExcludeTypes.Add(classType);
                            else parsed.IncludeTypes.Add(classType);
                        }
                        else if (!isNegated)
                        {
                            // Unknown explicit type filter should yield 0 results instead of silently ignoring it.
                            parsed.IncludeTypes.Add((ClassIDType)(-999999));
                        }
                        continue;
                    }

                    if (key.Equals("file", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            if (isNegated) parsed.ExcludeFiles.Add(value);
                            else parsed.IncludeFiles.Add(value);
                        }
                        continue;
                    }

                    if (key.Equals("container", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            if (isNegated) parsed.ExcludeContainers.Add(value);
                            else parsed.IncludeContainers.Add(value);
                        }
                        continue;
                    }

                    if (key.Equals("size", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseSizeConstraint(value, isNegated, out var sizeConstraint))
                        {
                            parsed.SizeConstraints.Add(sizeConstraint);
                        }
                        else
                        {
                            parsed.HasInvalidSizeFilter = true;
                        }
                        continue;
                    }

                    if (key.Equals("hash", StringComparison.OrdinalIgnoreCase))
                    {
                        var cleanHash = value.Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(cleanHash))
                        {
                            if (isNegated) parsed.ExcludeHashes.Add(cleanHash);
                            else parsed.IncludeHashes.Add(cleanHash);
                        }
                        continue;
                    }

                    if (key.Equals("uses", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            if (isNegated) parsed.ExcludeUsesTerms.Add(value.Trim());
                            else parsed.IncludeUsesTerms.Add(value.Trim());
                        }
                        continue;
                    }

                    if (key.Equals("usedby", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            if (isNegated) parsed.ExcludeUsedByTerms.Add(value.Trim());
                            else parsed.IncludeUsedByTerms.Add(value.Trim());
                        }
                        continue;
                    }
                }

                var textToken = Unquote(token);
                if (string.IsNullOrEmpty(textToken))
                {
                    continue;
                }

                if (query.UseRegex)
                {
                    try
                    {
                        var rx = new Regex(textToken, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexMatchTimeout);
                        if (isNegated) parsed.ExcludeRegexes.Add(rx);
                        else parsed.PositiveRegexes.Add(rx);
                    }
                    catch (ArgumentException ex)
                    {
                        errorMessage = $"Invalid regular expression '{textToken}': {ex.Message}";
                        return false;
                    }
                }
                else
                {
                    if (isNegated) parsed.ExcludeTerms.Add(textToken);
                    else parsed.PositiveTerms.Add(textToken);
                }
            }

            return true;
        }

        private static List<string> Tokenize(string input)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(input))
            {
                return tokens;
            }

            var sb = new StringBuilder(input.Length);
            var inQuotes = false;

            for (var i = 0; i < input.Length; i++)
            {
                var c = input[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    sb.Append(c);
                    continue;
                }

                if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (sb.Length > 0)
                    {
                        tokens.Add(sb.ToString());
                        sb.Clear();
                    }
                    continue;
                }

                sb.Append(c);
            }

            if (sb.Length > 0)
            {
                tokens.Add(sb.ToString());
            }

            return tokens;
        }

        private static string Unquote(string value)
        {
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                return value.Substring(1, value.Length - 2);
            }

            return value;
        }

        private static bool TryParseClassIdType(string text, out ClassIDType classType)
        {
            if (Enum.TryParse<ClassIDType>(text, ignoreCase: true, out classType))
            {
                return true;
            }

            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
            {
                classType = (ClassIDType)numeric;
                return true;
            }

            classType = ClassIDType.UnknownType;
            return false;
        }

        private static bool IsRegexMatchSafe(Regex regex, string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return false;
            }

            try
            {
                return regex.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        private static bool TryRegexMatchSafe(Regex regex, string input, out Match match)
        {
            try
            {
                match = regex.Match(input);
                return match.Success;
            }
            catch (RegexMatchTimeoutException)
            {
                match = Match.Empty;
                return false;
            }
        }

        private static string BuildMetadataDetail(string container, long pathId, long byteSize)
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(container))
            {
                parts.Add(container);
            }
            if (pathId != 0)
            {
                parts.Add($"PathID: {pathId.ToString(CultureInfo.InvariantCulture)}");
            }
            if (byteSize > 0)
            {
                parts.Add($"{byteSize:N0} B");
            }

            return string.Join(" • ", parts);
        }

        private static string FormatByteLimit(long bytes)
        {
            if (bytes >= 1024 * 1024)
            {
                return $"{bytes / (1024.0 * 1024.0):0.#} MiB";
            }
            if (bytes >= 1024)
            {
                return $"{bytes / 1024.0:0.#} KiB";
            }

            return $"{bytes:N0} B";
        }

        private static bool MatchesContainerConstraints(string container, ParsedQuery parsed)
        {
            for (var i = 0; i < parsed.IncludeContainers.Count; i++)
            {
                if (!container.Contains(parsed.IncludeContainers[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            for (var i = 0; i < parsed.ExcludeContainers.Count; i++)
            {
                if (container.Contains(parsed.ExcludeContainers[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchesSizeConstraints(long byteSize, ParsedQuery parsed)
        {
            if (parsed.HasInvalidSizeFilter)
            {
                return false;
            }

            for (var i = 0; i < parsed.SizeConstraints.Count; i++)
            {
                if (!parsed.SizeConstraints[i].Matches(byteSize))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryParseSizeConstraint(string raw, bool isNegated, out SizeConstraint constraint)
        {
            constraint = default;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var text = raw.Trim();
            SizeComparisonOp op;
            int valueStart;

            if (text.StartsWith(">=", StringComparison.Ordinal))
            {
                op = SizeComparisonOp.GreaterOrEqual;
                valueStart = 2;
            }
            else if (text.StartsWith("<=", StringComparison.Ordinal))
            {
                op = SizeComparisonOp.LessOrEqual;
                valueStart = 2;
            }
            else if (text.StartsWith(">", StringComparison.Ordinal))
            {
                op = SizeComparisonOp.Greater;
                valueStart = 1;
            }
            else if (text.StartsWith("<", StringComparison.Ordinal))
            {
                op = SizeComparisonOp.Less;
                valueStart = 1;
            }
            else if (text.StartsWith("=", StringComparison.Ordinal))
            {
                op = SizeComparisonOp.Equal;
                valueStart = 1;
            }
            else
            {
                op = SizeComparisonOp.Equal;
                valueStart = 0;
            }

            var numberPart = text.Substring(valueStart).Trim();
            if (numberPart.Length == 0)
            {
                return false;
            }

            long multiplier = 1;
            if (numberPart.EndsWith("GiB", StringComparison.OrdinalIgnoreCase) || numberPart.EndsWith("GB", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1024L * 1024L * 1024L;
                numberPart = numberPart.Substring(0, numberPart.Length - (numberPart.EndsWith("GiB", StringComparison.OrdinalIgnoreCase) ? 3 : 2));
            }
            else if (numberPart.EndsWith("MiB", StringComparison.OrdinalIgnoreCase) || numberPart.EndsWith("MB", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1024L * 1024L;
                numberPart = numberPart.Substring(0, numberPart.Length - (numberPart.EndsWith("MiB", StringComparison.OrdinalIgnoreCase) ? 3 : 2));
            }
            else if (numberPart.EndsWith("KiB", StringComparison.OrdinalIgnoreCase) || numberPart.EndsWith("KB", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1024L;
                numberPart = numberPart.Substring(0, numberPart.Length - (numberPart.EndsWith("KiB", StringComparison.OrdinalIgnoreCase) ? 3 : 2));
            }
            else if (numberPart.EndsWith("G", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1024L * 1024L * 1024L;
                numberPart = numberPart.Substring(0, numberPart.Length - 1);
            }
            else if (numberPart.EndsWith("M", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1024L * 1024L;
                numberPart = numberPart.Substring(0, numberPart.Length - 1);
            }
            else if (numberPart.EndsWith("K", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1024L;
                numberPart = numberPart.Substring(0, numberPart.Length - 1);
            }
            else if (numberPart.EndsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                numberPart = numberPart.Substring(0, numberPart.Length - 1);
            }

            numberPart = numberPart.Trim();
            if (!long.TryParse(numberPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawVal) || rawVal < 0)
            {
                return false;
            }

            if (rawVal > long.MaxValue / multiplier)
            {
                return false;
            }

            constraint = new SizeConstraint(op, rawVal * multiplier, isNegated);
            return true;
        }

        private static string ResolveMatchReason(string guidDetail, string hashDetail, ParsedQuery parsed, string fallbackReason)
        {
            if (!string.IsNullOrEmpty(guidDetail))
            {
                return "GUID";
            }
            if (!string.IsNullOrEmpty(hashDetail))
            {
                return "Hash";
            }
            if (parsed.IncludePathIds.Count > 0 && parsed.PositiveTerms.Count == 0 && parsed.PositiveRegexes.Count == 0)
            {
                return "PathID";
            }
            if ((parsed.IncludeUsesTerms.Count > 0 || parsed.IncludeUsedByTerms.Count > 0)
                && parsed.PositiveTerms.Count == 0 && parsed.PositiveRegexes.Count == 0)
            {
                return parsed.IncludeUsesTerms.Count > 0 ? "Uses" : "UsedBy";
            }
            if (parsed.IncludeContainers.Count > 0 && parsed.PositiveTerms.Count == 0 && parsed.PositiveRegexes.Count == 0)
            {
                return "Container";
            }
            if (parsed.SizeConstraints.Count > 0 && parsed.PositiveTerms.Count == 0 && parsed.PositiveRegexes.Count == 0)
            {
                return "Size";
            }

            return fallbackReason;
        }

        private static Dictionary<long, string> BuildLoadedContainerMap(SerializedFile sf)
        {
            var map = new Dictionary<long, string>();
            var objects = sf.SnapshotObjects();
            for (int i = 0; i < objects.Length; i++)
            {
                if (objects[i] is AssetBundle ab && ab.m_Container != null)
                {
                    foreach (var kvp in ab.m_Container)
                    {
                        var pptr = kvp.Value?.asset;
                        if (pptr != null && pptr.m_FileID == 0 && pptr.m_PathID != 0 && !string.IsNullOrWhiteSpace(kvp.Key))
                        {
                            map.TryAdd(pptr.m_PathID, kvp.Key);
                        }
                    }
                }
                else if (objects[i] is ResourceManager rm && rm.m_Container != null)
                {
                    foreach (var kvp in rm.m_Container)
                    {
                        var pptr = kvp.Value;
                        if (pptr != null && pptr.m_FileID == 0 && pptr.m_PathID != 0 && !string.IsNullOrWhiteSpace(kvp.Key))
                        {
                            map.TryAdd(pptr.m_PathID, kvp.Key);
                        }
                    }
                }
            }

            return map;
        }

        private static RelationFilterContext? BuildRelationFilterContext(
            ParsedQuery parsed,
            GlobalSearchQuery query,
            AssetsManager? assetsManager,
            SQLiteProjectIndexCache? sqliteCache,
            string? folderPath,
            string? signature,
            CancellationToken ct)
        {
            if (parsed.IncludeUsesTerms.Count == 0
                && parsed.ExcludeUsesTerms.Count == 0
                && parsed.IncludeUsedByTerms.Count == 0
                && parsed.ExcludeUsedByTerms.Count == 0)
            {
                return null;
            }

            AssetDependencyGraph? graph = query.DependencyGraph;
            if (graph == null && assetsManager != null && assetsManager.assetsFileList.Count > 0)
            {
                graph = AssetDependencyGraph.Build(assetsManager.assetsFileList);
            }

            bool hasSqlite = sqliteCache != null && !string.IsNullOrWhiteSpace(folderPath) && !string.IsNullOrWhiteSpace(signature);

            RelationMatchSet ResolveSet(string term, bool isUses)
            {
                var set = new RelationMatchSet();
                if (hasSqlite)
                {
                    var ids = isUses
                        ? sqliteCache!.FindAssetUniqueIdsUsingTerm(folderPath!, signature!, term, ct)
                        : sqliteCache!.FindAssetUniqueIdsUsedByTerm(folderPath!, signature!, term, ct);
                    foreach (var id in ids)
                    {
                        set.UniqueIds.Add(id);
                    }
                }

                if (graph != null)
                {
                    var anchorNodes = FindGraphNodesMatchingTerm(graph, term);
                    for (int i = 0; i < anchorNodes.Count; i++)
                    {
                        var anchor = anchorNodes[i];
                        if (isUses)
                        {
                            var consumers = graph.GetDirectConsumers(anchor.Key);
                            for (int e = 0; e < consumers.Count; e++)
                            {
                                if (graph.TryGetNode(consumers[e].Source, out var srcNode) && srcNode != null)
                                {
                                    set.AddNode(srcNode);
                                }
                            }
                        }
                        else
                        {
                            var deps = graph.GetDirectDependencies(anchor.Key);
                            for (int e = 0; e < deps.Count; e++)
                            {
                                if (deps[e].Target is { } targetKey
                                    && graph.TryGetNode(targetKey, out var targetNode)
                                    && targetNode != null)
                                {
                                    set.AddNode(targetNode);
                                }
                            }
                        }
                    }
                }

                return set;
            }

            var includeSets = new List<RelationMatchSet>();
            var excludeSets = new List<RelationMatchSet>();

            for (int i = 0; i < parsed.IncludeUsesTerms.Count; i++)
            {
                includeSets.Add(ResolveSet(parsed.IncludeUsesTerms[i], isUses: true));
            }
            for (int i = 0; i < parsed.IncludeUsedByTerms.Count; i++)
            {
                includeSets.Add(ResolveSet(parsed.IncludeUsedByTerms[i], isUses: false));
            }
            for (int i = 0; i < parsed.ExcludeUsesTerms.Count; i++)
            {
                excludeSets.Add(ResolveSet(parsed.ExcludeUsesTerms[i], isUses: true));
            }
            for (int i = 0; i < parsed.ExcludeUsedByTerms.Count; i++)
            {
                excludeSets.Add(ResolveSet(parsed.ExcludeUsedByTerms[i], isUses: false));
            }

            return new RelationFilterContext(includeSets, excludeSets);
        }

        private static List<AssetGraphNode> FindGraphNodesMatchingTerm(AssetDependencyGraph graph, string term)
        {
            var matched = new List<AssetGraphNode>();
            bool hasPathId = long.TryParse(term, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId);

            foreach (var node in graph.Nodes)
            {
                if ((hasPathId && node.Key.PathId == pathId)
                    || node.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || node.ContainerPath.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || node.Key.FormattedKey.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(node);
                }
            }

            return matched;
        }

        private static HashLookupContext? BuildHashLookupContext(ParsedQuery parsed, GlobalSearchQuery query)
        {
            if (parsed.IncludeHashes.Count == 0 && parsed.ExcludeHashes.Count == 0)
            {
                return null;
            }

            return new HashLookupContext(query.ContentHashesByUniqueId, query.SnapshotForContentHashes);
        }

        private enum SizeComparisonOp
        {
            Equal = 0,
            Greater = 1,
            GreaterOrEqual = 2,
            Less = 3,
            LessOrEqual = 4
        }

        private readonly record struct SizeConstraint(SizeComparisonOp Operator, long Value, bool IsNegated)
        {
            public bool Matches(long byteSize)
            {
                bool matched = Operator switch
                {
                    SizeComparisonOp.Greater => byteSize > Value,
                    SizeComparisonOp.GreaterOrEqual => byteSize >= Value,
                    SizeComparisonOp.Less => byteSize < Value,
                    SizeComparisonOp.LessOrEqual => byteSize <= Value,
                    _ => byteSize == Value
                };
                return IsNegated ? !matched : matched;
            }
        }

        private sealed class RelationMatchSet
        {
            public HashSet<string> UniqueIds { get; } = new(StringComparer.Ordinal);
            public HashSet<(string FileName, long PathId)> FileAndPathIds { get; } = new();
            public HashSet<(string RelativePath, long PathId)> RelativePathAndPathIds { get; } = new();

            public void AddNode(AssetGraphNode node)
            {
                if (!string.IsNullOrWhiteSpace(node.FileName))
                {
                    FileAndPathIds.Add((NormalizeFileKey(node.FileName), node.Key.PathId));
                }
                if (!string.IsNullOrWhiteSpace(node.RelativeFilePath))
                {
                    RelativePathAndPathIds.Add((NormalizePathKey(node.RelativeFilePath), node.Key.PathId));
                }
            }

            public bool Contains(string uid, string sfName, string origPath, long pathId)
            {
                if (!string.IsNullOrEmpty(uid) && UniqueIds.Contains(uid))
                {
                    return true;
                }

                return ContainsByLocation(sfName, origPath, pathId);
            }

            public bool ContainsSpan(ReadOnlySpan<char> uid, string sfName, string origPath, long pathId)
            {
                if (!uid.IsEmpty && UniqueIds.Count > 0)
                {
                    var lookup = UniqueIds.GetAlternateLookup<ReadOnlySpan<char>>();
                    if (lookup.Contains(uid))
                    {
                        return true;
                    }
                }

                return ContainsByLocation(sfName, origPath, pathId);
            }

            private bool ContainsByLocation(string sfName, string origPath, long pathId)
            {
                if (!string.IsNullOrEmpty(origPath) && RelativePathAndPathIds.Count > 0)
                {
                    var normOrig = NormalizePathKey(origPath);
                    foreach (var (rel, pid) in RelativePathAndPathIds)
                    {
                        if (pid == pathId && (string.Equals(normOrig, rel, StringComparison.OrdinalIgnoreCase)
                            || normOrig.EndsWith("/" + rel, StringComparison.OrdinalIgnoreCase)))
                        {
                            return true;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(sfName) && FileAndPathIds.Contains((NormalizeFileKey(sfName), pathId)))
                {
                    return true;
                }

                return false;
            }

            private static string NormalizeFileKey(string fileName) =>
                fileName.Trim().Replace('\\', '/').ToUpperInvariant();

            private static string NormalizePathKey(string path) =>
                path.Trim().Replace('\\', '/').TrimStart('/');
        }

        private sealed class RelationFilterContext
        {
            private readonly List<RelationMatchSet> _includeSets;
            private readonly List<RelationMatchSet> _excludeSets;

            public RelationFilterContext(List<RelationMatchSet> includeSets, List<RelationMatchSet> excludeSets)
            {
                _includeSets = includeSets;
                _excludeSets = excludeSets;
            }

            public bool Matches(string uid, string sfName, string origPath, long pathId)
            {
                for (int i = 0; i < _includeSets.Count; i++)
                {
                    if (!_includeSets[i].Contains(uid, sfName, origPath, pathId))
                    {
                        return false;
                    }
                }

                for (int i = 0; i < _excludeSets.Count; i++)
                {
                    if (_excludeSets[i].Contains(uid, sfName, origPath, pathId))
                    {
                        return false;
                    }
                }

                return true;
            }

            public bool MatchesSpan(ReadOnlySpan<char> uid, string sfName, string origPath, long pathId)
            {
                for (int i = 0; i < _includeSets.Count; i++)
                {
                    if (!_includeSets[i].ContainsSpan(uid, sfName, origPath, pathId))
                    {
                        return false;
                    }
                }

                for (int i = 0; i < _excludeSets.Count; i++)
                {
                    if (_excludeSets[i].ContainsSpan(uid, sfName, origPath, pathId))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private sealed class HashLookupContext
        {
            private readonly record struct SnapshotHashEntry(
                string NormalizedRelPath,
                string? ContentHash,
                string StructuralHash);

            private readonly IReadOnlyDictionary<string, string>? _byUniqueId;
            private readonly Dictionary<(string RelativePath, string FileName, long PathId), SnapshotHashEntry>? _snapshotByRelAndFile;
            private readonly Dictionary<(string FileName, long PathId), List<SnapshotHashEntry>>? _snapshotByFileName;
            private readonly Dictionary<string, string?> _computedCache = new(StringComparer.Ordinal);

            public HashLookupContext(
                IReadOnlyDictionary<string, string>? byUniqueId,
                PortableBuildSnapshot? snapshot)
            {
                _byUniqueId = byUniqueId;
                if (snapshot != null && snapshot.Assets.Count > 0)
                {
                    _snapshotByRelAndFile = new Dictionary<(string RelativePath, string FileName, long PathId), SnapshotHashEntry>(snapshot.Assets.Count);
                    _snapshotByFileName = new Dictionary<(string FileName, long PathId), List<SnapshotHashEntry>>(snapshot.Assets.Count);
                    for (int i = 0; i < snapshot.Assets.Count; i++)
                    {
                        var a = snapshot.Assets[i];
                        var relNorm = NormalizePathKey(a.RelativeFilePath);
                        var sfKey = (!string.IsNullOrEmpty(a.SerializedFileName) ? a.SerializedFileName : a.RelativeFilePath)
                            .Trim().Replace('\\', '/').ToUpperInvariant();
                        var entry = new SnapshotHashEntry(relNorm, a.ContentHash, a.StructuralFingerprint ?? string.Empty);

                        if (!string.IsNullOrEmpty(relNorm) && !string.IsNullOrEmpty(sfKey))
                        {
                            _snapshotByRelAndFile[(relNorm.ToUpperInvariant(), sfKey, a.PathId)] = entry;
                        }

                        if (!string.IsNullOrEmpty(sfKey))
                        {
                            if (!_snapshotByFileName.TryGetValue((sfKey, a.PathId), out var list))
                            {
                                list = new List<SnapshotHashEntry>(1);
                                _snapshotByFileName[(sfKey, a.PathId)] = list;
                            }
                            list.Add(entry);
                        }
                    }
                }
            }

            public bool Matches(
                string uid,
                string sfName,
                string origPath,
                long pathId,
                string originSourceHash,
                SerializedFile? sourceFile,
                AssetStudio.Object? realObject,
                AssetsManager? assetsManager,
                ParsedQuery parsed,
                CancellationToken ct,
                out string detail)
            {
                detail = string.Empty;
                var candidates = new List<string>(3);

                if (_byUniqueId != null && !string.IsNullOrEmpty(uid) && _byUniqueId.TryGetValue(uid, out var mapped) && !string.IsNullOrEmpty(mapped))
                {
                    candidates.Add(mapped);
                }

                if (_snapshotByRelAndFile != null || _snapshotByFileName != null)
                {
                    if (TryResolveSnapshotEntry(sfName, origPath, pathId, out var snapEntry))
                    {
                        if (!string.IsNullOrEmpty(snapEntry.ContentHash)) candidates.Add(snapEntry.ContentHash);
                        if (!string.IsNullOrEmpty(snapEntry.StructuralHash)) candidates.Add(snapEntry.StructuralHash);
                    }
                }

                if (candidates.Count == 0)
                {
                    var sf = sourceFile;
                    if (sf == null && assetsManager != null)
                    {
                        assetsManager.TryFindSerializedFile(sfName, origPath, out sf);
                    }

                    if (sf != null && sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(pathId, out var info))
                    {
                        string cacheKey = !string.IsNullOrEmpty(uid) ? uid : $"{origPath}|{sfName}#{pathId}";
                        if (!_computedCache.TryGetValue(cacheKey, out var computed))
                        {
                            var objForHash = realObject;
                            if (objForHash == null && (!sf.TryGetObject(pathId, out objForHash) || objForHash == null))
                            {
                                var classType = ClassIDTypeHelper.FromClassId(info.classID);
                                if (PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(classType, sf))
                                {
                                    try
                                    {
                                        using var localReader = sf.reader.Clone();
                                        objForHash = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info));
                                        objForHash?.DetachTemporaryReader();
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch
                                    {
                                        objForHash = null;
                                    }
                                }
                            }

                            computed = AssetDuplicateDetector.ComputeStreamingAssetSha256(sf, info, objForHash, out _, ct);
                            _computedCache[cacheKey] = computed;
                        }

                        if (!string.IsNullOrEmpty(computed))
                        {
                            candidates.Add(computed);
                        }
                    }
                }

                if (!string.IsNullOrEmpty(originSourceHash))
                {
                    candidates.Add(originSourceHash);
                }

                for (int i = 0; i < parsed.ExcludeHashes.Count; i++)
                {
                    var excl = parsed.ExcludeHashes[i];
                    for (int c = 0; c < candidates.Count; c++)
                    {
                        if (candidates[c].StartsWith(excl, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                }

                for (int i = 0; i < parsed.IncludeHashes.Count; i++)
                {
                    var incl = parsed.IncludeHashes[i];
                    string? hitHash = null;
                    for (int c = 0; c < candidates.Count; c++)
                    {
                        if (candidates[c].StartsWith(incl, StringComparison.OrdinalIgnoreCase))
                        {
                            hitHash = candidates[c];
                            break;
                        }
                    }

                    if (hitHash == null)
                    {
                        return false;
                    }

                    detail = $"Hash: {hitHash}";
                }

                return true;
            }

            private bool TryResolveSnapshotEntry(string sfName, string origPath, long pathId, out SnapshotHashEntry matched)
            {
                matched = default;
                var normOrig = NormalizePathKey(origPath);
                var sfKey = !string.IsNullOrEmpty(sfName)
                    ? sfName.Trim().Replace('\\', '/').ToUpperInvariant()
                    : string.Empty;

                if (_snapshotByRelAndFile != null && !string.IsNullOrEmpty(normOrig) && !string.IsNullOrEmpty(sfKey))
                {
                    if (_snapshotByRelAndFile.TryGetValue((normOrig.ToUpperInvariant(), sfKey, pathId), out matched))
                    {
                        return true;
                    }
                }

                if (_snapshotByFileName != null && !string.IsNullOrEmpty(sfKey))
                {
                    if (_snapshotByFileName.TryGetValue((sfKey, pathId), out var list))
                    {
                        if (!string.IsNullOrEmpty(normOrig))
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                var rel = list[i].NormalizedRelPath;
                                if (!string.IsNullOrEmpty(rel)
                                    && (string.Equals(normOrig, rel, StringComparison.OrdinalIgnoreCase)
                                        || normOrig.EndsWith("/" + rel, StringComparison.OrdinalIgnoreCase)))
                                {
                                    matched = list[i];
                                    return true;
                                }
                            }
                        }

                        if (list.Count == 1)
                        {
                            matched = list[0];
                            return true;
                        }
                    }
                }

                return false;
            }

            private static string NormalizePathKey(string? path) =>
                string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Replace('\\', '/').TrimStart('/');
        }

        private sealed class ParsedQuery
        {
            public List<string> PositiveTerms { get; } = new();
            public List<string> ExcludeTerms { get; } = new();
            public List<Regex> PositiveRegexes { get; } = new();
            public List<Regex> ExcludeRegexes { get; } = new();
            public HashSet<long> IncludePathIds { get; } = new();
            public HashSet<long> ExcludePathIds { get; } = new();
            public bool HasInvalidPathIdFilter { get; set; }
            public bool HasInvalidSizeFilter { get; set; }
            public List<string> IncludeGuids { get; } = new();
            public HashSet<ClassIDType> IncludeTypes { get; } = new();
            public HashSet<ClassIDType> ExcludeTypes { get; } = new();
            public List<string> IncludeFiles { get; } = new();
            public List<string> ExcludeFiles { get; } = new();
            public List<string> IncludeContainers { get; } = new();
            public List<string> ExcludeContainers { get; } = new();
            public List<SizeConstraint> SizeConstraints { get; } = new();
            public List<string> IncludeHashes { get; } = new();
            public List<string> ExcludeHashes { get; } = new();
            public List<string> IncludeUsesTerms { get; } = new();
            public List<string> ExcludeUsesTerms { get; } = new();
            public List<string> IncludeUsedByTerms { get; } = new();
            public List<string> ExcludeUsedByTerms { get; } = new();

            public bool IsEmpty =>
                PositiveTerms.Count == 0
                && ExcludeTerms.Count == 0
                && PositiveRegexes.Count == 0
                && ExcludeRegexes.Count == 0
                && IncludePathIds.Count == 0
                && ExcludePathIds.Count == 0
                && !HasInvalidPathIdFilter
                && !HasInvalidSizeFilter
                && IncludeGuids.Count == 0
                && IncludeTypes.Count == 0
                && ExcludeTypes.Count == 0
                && IncludeFiles.Count == 0
                && ExcludeFiles.Count == 0
                && IncludeContainers.Count == 0
                && ExcludeContainers.Count == 0
                && SizeConstraints.Count == 0
                && IncludeHashes.Count == 0
                && ExcludeHashes.Count == 0
                && IncludeUsesTerms.Count == 0
                && ExcludeUsesTerms.Count == 0
                && IncludeUsedByTerms.Count == 0
                && ExcludeUsedByTerms.Count == 0;
        }
    }
}
