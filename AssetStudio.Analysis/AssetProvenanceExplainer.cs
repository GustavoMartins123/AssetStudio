#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio;
using AssetStudio.Indexing.Graph;

namespace AssetStudio.Analysis
{
    public sealed class ExternalStreamedRangeInfo
    {
        public string ResourcePath { get; init; } = string.Empty;
        public long Offset { get; init; }
        public long Size { get; init; }
    }

    public sealed class ProvenanceChainStep
    {
        public string AssetKey { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string RelationLabel { get; init; } = string.Empty;
        public string EvidenceKind { get; init; } = string.Empty;
    }

    public sealed class ProvenanceDependencyChain
    {
        public string Direction { get; init; } = string.Empty;
        public int HopCount { get; init; }
        public IReadOnlyList<ProvenanceChainStep> Steps { get; init; } = Array.Empty<ProvenanceChainStep>();
        public string Summary { get; init; } = string.Empty;
    }

    public sealed class ProvenanceImpactSummary
    {
        public ImpactOperationKind Operation { get; init; }
        public int ProvenDirectConsumerCount { get; init; }
        public int ProvenTransitiveConsumerCount { get; init; }
        public int AffectedExternalFileCount { get; init; }
        public int WarningCount { get; init; }
        public IReadOnlyList<string> AffectedExternalFiles { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> DirectRewriteFiles { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
        public string Guidance { get; init; } = string.Empty;
    }

    public sealed class AssetProvenanceReport
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string AssetKey { get; init; } = string.Empty;
        public string AssetUniqueId { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public ClassIDType AssetType { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string ContainerPath { get; init; } = string.Empty;
        public string BundleOrContainerFile { get; init; } = string.Empty;
        public string SerializedFileName { get; init; } = string.Empty;
        public string UnityVersion { get; init; } = string.Empty;
        public long PathId { get; init; }
        public long SerializedByteStart { get; init; }
        public long SerializedByteSize { get; init; }
        public string AssetGuid { get; init; } = string.Empty;
        public string? ContentSha256 { get; init; }
        public ExternalStreamedRangeInfo? ExternalResourceRange { get; init; }
        public string ExistenceReason { get; init; } = string.Empty;
        public IReadOnlyList<string> RootAnchors { get; init; } = Array.Empty<string>();
        public IReadOnlyList<ProvenanceChainStep> DirectIncomingReferences { get; init; } = Array.Empty<ProvenanceChainStep>();
        public IReadOnlyList<ProvenanceChainStep> DirectOutgoingDependencies { get; init; } = Array.Empty<ProvenanceChainStep>();
        public IReadOnlyList<ProvenanceDependencyChain> IncomingChains { get; init; } = Array.Empty<ProvenanceDependencyChain>();
        public IReadOnlyList<ProvenanceDependencyChain> OutgoingChains { get; init; } = Array.Empty<ProvenanceDependencyChain>();
        public ProvenanceImpactSummary? ModifyImpact { get; init; }
        public ProvenanceImpactSummary? DeleteImpact { get; init; }

        public string ToJson(bool indented = true) => AssetProvenanceExplainer.ToJson(this, indented);
        public string ToMarkdown() => AssetProvenanceExplainer.ToMarkdown(this);
        public string ToPlainText() => AssetProvenanceExplainer.ToPlainText(this);
    }

    public static class AssetProvenanceExplainer
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private static readonly CompactEdgeFilter DirectOutgoingStrictFilter = new(
            includeProven: true,
            includeHeuristic: false,
            includeAmbiguous: true,
            includeMissing: true,
            includeIncompatible: true,
            includeCircular: true);

        private static readonly CompactEdgeFilter OutgoingTraversalStrictFilter = new(
            includeProven: true,
            includeHeuristic: false,
            includeAmbiguous: false,
            includeMissing: false,
            includeIncompatible: true,
            includeCircular: true);

        private static readonly JsonSerializerOptions IndentedJsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly record struct CachedNodeDisplay(
            string AssetKey,
            string Name,
            ClassIDType AssetType,
            string TypeName,
            string ShortLabel);

        public static AssetProvenanceReport Explain(
            AssetDependencyGraph graph,
            ScopedAssetKey targetKey,
            IReadOnlyList<SerializedFile>? loadedFiles = null,
            PortableBuildSnapshot? snapshot = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(graph);
            return ExplainCore(graph, targetKey, loadedFiles, snapshot, snapshotIndex: null, ct);
        }

        internal static Dictionary<long, List<PortableSnapshotAssetEntry>> BuildSnapshotAssetIndex(PortableBuildSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            var index = new Dictionary<long, List<PortableSnapshotAssetEntry>>();
            for (int i = 0; i < snapshot.Assets.Count; i++)
            {
                var entry = snapshot.Assets[i];
                if (!index.TryGetValue(entry.PathId, out var list))
                {
                    list = new List<PortableSnapshotAssetEntry>(1);
                    index[entry.PathId] = list;
                }
                list.Add(entry);
            }
            return index;
        }

        internal static AssetProvenanceReport ExplainCore(
            AssetDependencyGraph graph,
            ScopedAssetKey targetKey,
            IReadOnlyList<SerializedFile>? loadedFiles,
            PortableBuildSnapshot? snapshot,
            Dictionary<long, List<PortableSnapshotAssetEntry>>? snapshotIndex,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            bool hasNode = graph.TryGetNodeId(targetKey, out int targetNodeId);
            AssetGraphNode? node = hasNode ? graph.MaterializeNode(targetNodeId) : null;
            string name = node?.Name ?? string.Empty;
            var assetType = node?.Type ?? ClassIDType.UnknownType;
            string typeName = AssetItem.GetCachedTypeString(assetType);
            string sfName = SanitizeFileName(node?.FileName);
            string relFile = SanitizePortablePath(node?.RelativeFilePath);
            string containerPath = node?.ContainerPath ?? string.Empty;
            long byteStart = 0;
            long byteSize = node?.ByteSize ?? 0;
            string unityVersion = string.Empty;
            string? contentSha256 = null;
            ExternalStreamedRangeInfo? externalRange = null;
            string assetUniqueId = string.Empty;
            string assetGuid = string.Empty;

            if (snapshot != null)
            {
                var snapAsset = snapshotIndex != null
                    ? FindSnapshotAssetIndexed(snapshotIndex, relFile, sfName, targetKey.PathId)
                    : FindSnapshotAsset(snapshot, relFile, sfName, targetKey.PathId);
                if (snapAsset != null)
                {
                    if (string.IsNullOrEmpty(name)) name = snapAsset.Name;
                    if (assetType == ClassIDType.UnknownType)
                    {
                        assetType = snapAsset.Type;
                        typeName = AssetItem.GetCachedTypeString(assetType);
                    }
                    if (string.IsNullOrEmpty(containerPath)) containerPath = snapAsset.ContainerPath;
                    if (string.IsNullOrEmpty(relFile)) relFile = snapAsset.RelativeFilePath;
                    if (string.IsNullOrEmpty(sfName)) sfName = SanitizeFileName(snapAsset.SerializedFileName);
                    if (byteSize == 0) byteSize = snapAsset.ByteSize;
                    contentSha256 = snapAsset.ContentHash;

                    if (snapAsset.ExternalResources is { Count: > 0 })
                    {
                        var ext = snapAsset.ExternalResources[0];
                        externalRange = new ExternalStreamedRangeInfo
                        {
                            ResourcePath = ext.RelativePath,
                            Offset = ext.Offset,
                            Size = ext.Size
                        };
                    }

                    var snapFile = snapshot.Files.FirstOrDefault(f =>
                        string.Equals(f.RelativePath, snapAsset.RelativeFilePath, StringComparison.OrdinalIgnoreCase));
                    if (snapFile != null && !string.IsNullOrWhiteSpace(snapFile.UnityVersion))
                    {
                        unityVersion = snapFile.UnityVersion;
                    }
                }
            }

            SerializedFile? matchedSf = FindMatchingSerializedFile(loadedFiles, graph, targetKey, sfName);
            Object? resolvedObj = null;
            if (matchedSf != null)
            {
                if (string.IsNullOrWhiteSpace(unityVersion))
                {
                    unityVersion = matchedSf.unityVersion ?? string.Empty;
                }
                if (string.IsNullOrWhiteSpace(sfName))
                {
                    sfName = SanitizeFileName(matchedSf.fileName);
                }

                assetUniqueId = AssetHandle.BuildUniqueID(matchedSf, targetKey.PathId);

                if (matchedSf.ObjectInfoDic != null && matchedSf.ObjectInfoDic.TryGetValue(targetKey.PathId, out var info))
                {
                    byteStart = info.byteStart;
                    if (byteSize == 0) byteSize = info.byteSize;
                    if (assetType == ClassIDType.UnknownType)
                    {
                        assetType = ClassIDTypeHelper.FromClassId(info.classID);
                        typeName = AssetItem.GetCachedTypeString(assetType);
                    }

                    if (matchedSf.TryGetObject(targetKey.PathId, out var loadedObj) && loadedObj != null)
                    {
                        resolvedObj = loadedObj;
                    }
                    else
                    {
                        try
                        {
                            using var localReader = matchedSf.reader.Clone();
                            resolvedObj = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, matchedSf, info));
                            resolvedObj?.DetachTemporaryReader();
                        }
                        catch
                        {
                            resolvedObj = null;
                        }
                    }

                    if (string.IsNullOrEmpty(contentSha256))
                    {
                        contentSha256 = AssetDuplicateDetector.ComputeStreamingAssetSha256(matchedSf, info, resolvedObj, out _, ct);
                    }

                    if (externalRange == null && PortableBuildSnapshotBuilder.TryGetExternalStreamedResourceInfo(
                        matchedSf,
                        resolvedObj,
                        out _,
                        out string srcPath,
                        out long extOffset,
                        out long extSize))
                    {
                        externalRange = new ExternalStreamedRangeInfo
                        {
                            ResourcePath = SanitizeExternalResourcePath(srcPath),
                            Offset = extOffset,
                            Size = extSize
                        };
                    }
                }
            }

            if (resolvedObj is MonoScript ms)
            {
                assetGuid = UnityProjectGuidUtility.ComputeScriptGuid(ms.m_AssemblyName, ms.m_Namespace, ms.m_ClassName);
            }
            else if (!string.IsNullOrEmpty(sfName) || targetKey.PathId != 0)
            {
                assetGuid = UnityProjectGuidUtility.ComputeAssetGuid(
                    typeName,
                    !string.IsNullOrEmpty(sfName) ? sfName : relFile,
                    targetKey.PathId,
                    string.IsNullOrWhiteSpace(name) ? null : name);
            }

            var directIncoming = new List<ProvenanceChainStep>();
            var directOutgoing = new List<ProvenanceChainStep>();
            List<ProvenanceDependencyChain> incomingChains;
            List<ProvenanceDependencyChain> outgoingChains;
            List<string> rootAnchors;

            if (hasNode)
            {
                var compact = graph.CompactGraph;
                var displayCache = new Dictionary<int, CachedNodeDisplay>();
                var incomingFilter = CompactEdgeFilter.ProvenAndCircular;

                var incomingEdgeIds = compact.GetIncomingEdgeIds(targetNodeId);
                for (int i = 0; i < incomingEdgeIds.Length; i++)
                {
                    int edgeId = incomingEdgeIds[i];
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                    if (!edge.Matches(in incomingFilter))
                    {
                        continue;
                    }

                    var srcDisplay = GetOrCacheNodeDisplay(graph, displayCache, edge.SourceNode);
                    directIncoming.Add(new ProvenanceChainStep
                    {
                        AssetKey = srcDisplay.AssetKey,
                        Name = srcDisplay.Name,
                        AssetType = srcDisplay.AssetType,
                        TypeName = srcDisplay.TypeName,
                        RelationLabel = graph.FormatEdgeRelationLabel(in edge),
                        EvidenceKind = edge.EvidenceKind.ToString()
                    });
                }
                directIncoming.Sort(CompareSteps);

                var outgoingEdgeIds = compact.GetOutgoingEdgeIds(targetNodeId);
                for (int i = 0; i < outgoingEdgeIds.Length; i++)
                {
                    int edgeId = outgoingEdgeIds[i];
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                    if (!edge.Matches(in DirectOutgoingStrictFilter))
                    {
                        continue;
                    }

                    string relation = graph.FormatEdgeRelationLabel(in edge);
                    string evidence = edge.EvidenceKind.ToString();
                    if (edge.TargetNode >= 0)
                    {
                        var tgtDisplay = GetOrCacheNodeDisplay(graph, displayCache, edge.TargetNode);
                        directOutgoing.Add(new ProvenanceChainStep
                        {
                            AssetKey = tgtDisplay.AssetKey,
                            Name = tgtDisplay.Name,
                            AssetType = tgtDisplay.AssetType,
                            TypeName = tgtDisplay.TypeName,
                            RelationLabel = relation,
                            EvidenceKind = evidence
                        });
                    }
                    else
                    {
                        string extFile = graph.FormatEdgeExternalFileName(edgeId);
                        directOutgoing.Add(new ProvenanceChainStep
                        {
                            AssetKey = string.IsNullOrEmpty(extFile) ? "<unresolved>" : extFile,
                            Name = graph.FormatEdgeReason(edgeId),
                            AssetType = ClassIDType.UnknownType,
                            TypeName = edge.ResolutionStatus.ToString(),
                            RelationLabel = relation,
                            EvidenceKind = evidence
                        });
                    }
                }
                directOutgoing.Sort(CompareSteps);

                incomingChains = BuildIncomingChains(graph, targetNodeId, displayCache, out rootAnchors, ct);
                outgoingChains = BuildOutgoingChains(graph, targetNodeId, displayCache, ct);
            }
            else
            {
                incomingChains = new List<ProvenanceDependencyChain>(0);
                outgoingChains = new List<ProvenanceDependencyChain>(0);
                rootAnchors = new List<string>(0);
            }

            AssetImpactAnalyzer.AnalyzeModifyAndRemove(graph, targetKey, out var modifyReport, out var deleteReport);
            var modifySummary = ToImpactSummary(modifyReport);
            var deleteSummary = ToImpactSummary(deleteReport);

            string displayName = string.IsNullOrWhiteSpace(name) ? $"{typeName} ({targetKey.PathId})" : name;
            string existenceReason = BuildExistenceReason(
                displayName,
                typeName,
                containerPath,
                relFile,
                directIncoming.Count,
                modifySummary.ProvenTransitiveConsumerCount,
                rootAnchors);

            return new AssetProvenanceReport
            {
                SchemaVersion = AssetProvenanceReport.CurrentSchemaVersion,
                AssetKey = targetKey.FormattedKey,
                AssetUniqueId = assetUniqueId,
                Name = displayName,
                AssetType = assetType,
                TypeName = typeName,
                ContainerPath = containerPath,
                BundleOrContainerFile = !string.IsNullOrEmpty(relFile) ? relFile : sfName,
                SerializedFileName = sfName,
                UnityVersion = unityVersion,
                PathId = targetKey.PathId,
                SerializedByteStart = byteStart,
                SerializedByteSize = byteSize,
                AssetGuid = assetGuid,
                ContentSha256 = contentSha256,
                ExternalResourceRange = externalRange,
                ExistenceReason = existenceReason,
                RootAnchors = rootAnchors,
                DirectIncomingReferences = directIncoming,
                DirectOutgoingDependencies = directOutgoing,
                IncomingChains = incomingChains,
                OutgoingChains = outgoingChains,
                ModifyImpact = modifySummary,
                DeleteImpact = deleteSummary
            };
        }

        public static AssetProvenanceReport ExplainObject(
            Object asset,
            AssetDependencyGraph? graph = null,
            string? baseDirectory = null,
            PortableBuildSnapshot? snapshot = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(asset);
            if (asset.assetsFile == null)
            {
                throw new ArgumentException("Asset is not associated with a SerializedFile.", nameof(asset));
            }

            IReadOnlyList<SerializedFile> files = asset.assetsFile.assetsManager?.assetsFileList is { Count: > 0 } loaded
                ? loaded
                : new[] { asset.assetsFile };

            var effectiveGraph = graph ?? AssetDependencyGraph.Build(
                files,
                new DependencyGraphBuildOptions { BaseDirectory = baseDirectory });
            var key = effectiveGraph.GetAssetKey(asset);
            return Explain(effectiveGraph, key, files, snapshot, ct);
        }

        public static AssetProvenanceReport? ExplainFromSqliteCache(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string assetUniqueId,
            PortableBuildSnapshot? snapshot = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ct.ThrowIfCancellationRequested();

            var meta = cache.LoadAssetProvenanceMetadata(folderPath, signature, assetUniqueId, ct);
            if (meta == null)
            {
                return null;
            }

            string typeName = AssetItem.GetCachedTypeString(meta.AssetType);
            string sfName = SanitizeFileName(meta.SerializedFileName);
            string relPath = !string.IsNullOrWhiteSpace(meta.RelativePath)
                ? SanitizePortablePath(meta.RelativePath)
                : sfName;
            string displayName = string.IsNullOrWhiteSpace(meta.Name) ? $"{typeName} ({meta.PathId})" : meta.Name;
            string assetKey = $"{relPath}#{meta.PathId}";

            string? sha256 = null;
            ExternalStreamedRangeInfo? extRange = null;
            if (snapshot != null)
            {
                var snapAsset = FindSnapshotAsset(snapshot, relPath, sfName, meta.PathId);
                if (snapAsset != null)
                {
                    sha256 = snapAsset.ContentHash;
                    if (snapAsset.ExternalResources is { Count: > 0 })
                    {
                        var ext = snapAsset.ExternalResources[0];
                        extRange = new ExternalStreamedRangeInfo
                        {
                            ResourcePath = ext.RelativePath,
                            Offset = ext.Offset,
                            Size = ext.Size
                        };
                    }
                }
            }

            string guid = UnityProjectGuidUtility.ComputeAssetGuid(
                typeName,
                !string.IsNullOrEmpty(sfName) ? sfName : relPath,
                meta.PathId,
                string.IsNullOrWhiteSpace(meta.Name) ? null : meta.Name);

            var incomingEntries = meta.IncomingReferences
                .Select(static r => (Item: r, Step: BuildSqliteStep(r)))
                .OrderBy(static e => e.Step.AssetKey, StringComparer.Ordinal)
                .ThenBy(static e => e.Step.RelationLabel, StringComparer.Ordinal)
                .ToList();

            var outgoingEntries = meta.OutgoingReferences
                .Select(static r => (Item: r, Step: BuildSqliteStep(r)))
                .OrderBy(static e => e.Step.AssetKey, StringComparer.Ordinal)
                .ThenBy(static e => e.Step.RelationLabel, StringComparer.Ordinal)
                .ToList();

            var incomingSteps = incomingEntries.Select(static e => e.Step).ToList();
            var outgoingSteps = outgoingEntries.Select(static e => e.Step).ToList();

            var incomingChains = incomingEntries
                .Select(e =>
                {
                    var s = e.Step;
                    string suffix = FormatSqliteStatusTag(e.Item);
                    return new ProvenanceDependencyChain
                    {
                        Direction = "Incoming",
                        HopCount = 1,
                        Steps = new[] { s },
                        Summary = $"{s.Name} [{s.TypeName}] --({s.RelationLabel}{suffix})--> {displayName} [{typeName}]"
                    };
                })
                .ToList();

            var outgoingChains = outgoingEntries
                .Select(e =>
                {
                    var s = e.Step;
                    string suffix = FormatSqliteStatusTag(e.Item);
                    return new ProvenanceDependencyChain
                    {
                        Direction = "Outgoing",
                        HopCount = 1,
                        Steps = new[] { s },
                        Summary = $"{displayName} [{typeName}] --({s.RelationLabel}{suffix})--> {s.Name} [{s.TypeName}]"
                    };
                })
                .ToList();

            var provenIncoming = incomingEntries.Where(static e => e.Item.IsProven).ToList();
            int provenIncomingCount = provenIncoming.Count;
            int unprovenIncomingCount = incomingEntries.Count - provenIncomingCount;

            var rootAnchors = provenIncoming
                .Select(static e => $"{e.Step.Name} ({e.Step.TypeName}, {e.Step.AssetKey})")
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var affectedExternalFiles = provenIncoming
                .Select(e => SanitizeFileName(e.Item.SerializedFileName))
                .Where(f => !string.IsNullOrEmpty(f) && !string.Equals(f, sfName, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var warnings = new List<string>();
            if (provenIncomingCount > 0)
            {
                warnings.Add($"Deleting this asset will break {provenIncomingCount.ToString("N0", CultureInfo.InvariantCulture)} proven direct indexed consumer reference(s).");
            }
            if (unprovenIncomingCount > 0)
            {
                warnings.Add($"{unprovenIncomingCount.ToString("N0", CultureInfo.InvariantCulture)} incoming reference(s) are heuristic or unresolved and excluded from proven consumer counts.");
            }
            int unresolvedOutgoingCount = outgoingEntries.Count(static e => !e.Item.IsResolved || e.Item.ResolutionStatus != AssetReferenceResolutionStatus.Resolved);
            if (unresolvedOutgoingCount > 0)
            {
                warnings.Add($"{unresolvedOutgoingCount.ToString("N0", CultureInfo.InvariantCulture)} outgoing reference(s) are unresolved or non-clean in the index.");
            }

            var modifyWarnings = provenIncomingCount > 0 ? warnings.Skip(1).ToList() : warnings;
            var modifyImpact = new ProvenanceImpactSummary
            {
                Operation = ImpactOperationKind.Modify,
                ProvenDirectConsumerCount = provenIncomingCount,
                ProvenTransitiveConsumerCount = provenIncomingCount,
                AffectedExternalFileCount = affectedExternalFiles.Count,
                WarningCount = modifyWarnings.Count,
                AffectedExternalFiles = affectedExternalFiles,
                DirectRewriteFiles = affectedExternalFiles,
                Warnings = modifyWarnings,
                Guidance = provenIncomingCount == 0
                    ? "No proven indexed consumers reference this asset; in-place modification is isolated."
                    : $"Modifying this asset affects {provenIncomingCount.ToString("N0", CultureInfo.InvariantCulture)} proven direct indexed consumer(s) across {affectedExternalFiles.Count.ToString("N0", CultureInfo.InvariantCulture)} external file(s)."
            };

            var deleteImpact = new ProvenanceImpactSummary
            {
                Operation = ImpactOperationKind.Remove,
                ProvenDirectConsumerCount = provenIncomingCount,
                ProvenTransitiveConsumerCount = provenIncomingCount,
                AffectedExternalFileCount = affectedExternalFiles.Count,
                WarningCount = warnings.Count,
                AffectedExternalFiles = affectedExternalFiles,
                DirectRewriteFiles = affectedExternalFiles,
                Warnings = warnings,
                Guidance = provenIncomingCount == 0
                    ? "No proven indexed consumers reference this asset; removal leaves no proven indexed dangling references."
                    : $"Deleting this asset leaves dangling references in {provenIncomingCount.ToString("N0", CultureInfo.InvariantCulture)} proven direct consumer(s); update consumers first."
            };

            return new AssetProvenanceReport
            {
                SchemaVersion = AssetProvenanceReport.CurrentSchemaVersion,
                AssetKey = assetKey,
                AssetUniqueId = meta.AssetUniqueId,
                Name = displayName,
                AssetType = meta.AssetType,
                TypeName = typeName,
                ContainerPath = meta.Container,
                BundleOrContainerFile = relPath,
                SerializedFileName = sfName,
                UnityVersion = meta.UnityVersion,
                PathId = meta.PathId,
                SerializedByteStart = meta.ByteStart,
                SerializedByteSize = meta.ByteSize,
                AssetGuid = guid,
                ContentSha256 = sha256,
                ExternalResourceRange = extRange,
                ExistenceReason = BuildExistenceReason(displayName, typeName, meta.Container, relPath, provenIncomingCount, provenIncomingCount, rootAnchors),
                RootAnchors = rootAnchors,
                DirectIncomingReferences = incomingSteps,
                DirectOutgoingDependencies = outgoingSteps,
                IncomingChains = incomingChains,
                OutgoingChains = outgoingChains,
                ModifyImpact = modifyImpact,
                DeleteImpact = deleteImpact
            };
        }

        public static string ToJson(AssetProvenanceReport report, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            return JsonSerializer.Serialize(report, indented ? IndentedJsonOptions : CompactJsonOptions);
        }

        public static void ExportJson(AssetProvenanceReport report, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            File.WriteAllText(outputPath, ToJson(report, indented), Utf8NoBom);
        }

        public static string ToMarkdown(AssetProvenanceReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder(1024);
            sb.AppendLine($"# Asset Provenance: {report.Name}");
            sb.AppendLine();
            sb.AppendLine("## Origin & Identity");
            sb.AppendLine();
            sb.AppendLine($"- **Asset Key**: `{report.AssetKey}`");
            sb.AppendLine($"- **Type**: `{report.TypeName}` (`{(int)report.AssetType}`)");
            sb.AppendLine($"- **PathID**: `{report.PathId.ToString(CultureInfo.InvariantCulture)}`");
            if (!string.IsNullOrEmpty(report.AssetGuid))
            {
                sb.AppendLine($"- **GUID**: `{report.AssetGuid}`");
            }
            sb.AppendLine($"- **Bundle / Container File**: `{report.BundleOrContainerFile}`");
            sb.AppendLine($"- **SerializedFile**: `{report.SerializedFileName}`");
            if (!string.IsNullOrEmpty(report.ContainerPath))
            {
                sb.AppendLine($"- **Container Path**: `{report.ContainerPath}`");
            }
            if (!string.IsNullOrEmpty(report.UnityVersion))
            {
                sb.AppendLine($"- **Unity Version**: `{report.UnityVersion}`");
            }
            sb.AppendLine($"- **Serialized Bytes**: {report.SerializedByteSize.ToString("N0", CultureInfo.InvariantCulture)} B (offset {report.SerializedByteStart.ToString("N0", CultureInfo.InvariantCulture)})");
            if (!string.IsNullOrEmpty(report.ContentSha256))
            {
                sb.AppendLine($"- **Content SHA-256**: `{report.ContentSha256}`");
            }
            if (report.ExternalResourceRange != null)
            {
                sb.AppendLine($"- **External Streamed Resource**: `{report.ExternalResourceRange.ResourcePath}` (offset {report.ExternalResourceRange.Offset.ToString("N0", CultureInfo.InvariantCulture)}, size {report.ExternalResourceRange.Size.ToString("N0", CultureInfo.InvariantCulture)} B)");
            }

            sb.AppendLine();
            sb.AppendLine("## Why This Asset Exists");
            sb.AppendLine();
            sb.AppendLine(report.ExistenceReason);

            if (report.IncomingChains.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Incoming Dependency Chains");
                sb.AppendLine();
                for (int i = 0; i < report.IncomingChains.Count; i++)
                {
                    sb.AppendLine($"- ({report.IncomingChains[i].HopCount} hop(s)) {report.IncomingChains[i].Summary}");
                }
            }

            if (report.OutgoingChains.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Outgoing Dependency Chains");
                sb.AppendLine();
                for (int i = 0; i < report.OutgoingChains.Count; i++)
                {
                    sb.AppendLine($"- ({report.OutgoingChains[i].HopCount} hop(s)) {report.OutgoingChains[i].Summary}");
                }
            }

            if (report.ModifyImpact != null || report.DeleteImpact != null)
            {
                sb.AppendLine();
                sb.AppendLine("## Change Impact Summary");
                sb.AppendLine();
                if (report.ModifyImpact != null)
                {
                    sb.AppendLine($"- **If Modified**: {report.ModifyImpact.Guidance}");
                }
                if (report.DeleteImpact != null)
                {
                    sb.AppendLine($"- **If Deleted**: {report.DeleteImpact.Guidance}");
                    for (int i = 0; i < report.DeleteImpact.Warnings.Count; i++)
                    {
                        sb.AppendLine($"  - Warning: {report.DeleteImpact.Warnings[i]}");
                    }
                }
            }

            return sb.ToString();
        }

        public static void ExportMarkdown(AssetProvenanceReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            File.WriteAllText(outputPath, ToMarkdown(report), Utf8NoBom);
        }

        public static string ToPlainText(AssetProvenanceReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sb = new StringBuilder(1024);
            sb.AppendLine($"Asset Provenance: {report.Name} [{report.TypeName}]");
            sb.AppendLine($"  Key: {report.AssetKey}");
            sb.AppendLine($"  PathID: {report.PathId.ToString(CultureInfo.InvariantCulture)}");
            if (!string.IsNullOrEmpty(report.AssetGuid)) sb.AppendLine($"  GUID: {report.AssetGuid}");
            sb.AppendLine($"  Container File: {report.BundleOrContainerFile}");
            sb.AppendLine($"  SerializedFile: {report.SerializedFileName}");
            if (!string.IsNullOrEmpty(report.ContainerPath)) sb.AppendLine($"  Container Path: {report.ContainerPath}");
            if (!string.IsNullOrEmpty(report.UnityVersion)) sb.AppendLine($"  Unity Version: {report.UnityVersion}");
            sb.AppendLine($"  Size: {report.SerializedByteSize.ToString("N0", CultureInfo.InvariantCulture)} B (offset {report.SerializedByteStart.ToString("N0", CultureInfo.InvariantCulture)})");
            if (!string.IsNullOrEmpty(report.ContentSha256)) sb.AppendLine($"  SHA-256: {report.ContentSha256}");
            if (report.ExternalResourceRange != null)
            {
                sb.AppendLine($"  Streamed Resource: {report.ExternalResourceRange.ResourcePath} [offset={report.ExternalResourceRange.Offset}, size={report.ExternalResourceRange.Size}]");
            }
            sb.AppendLine($"  Reason: {report.ExistenceReason}");
            sb.AppendLine($"  Direct Incoming: {report.DirectIncomingReferences.Count}, Direct Outgoing: {report.DirectOutgoingDependencies.Count}");
            sb.AppendLine($"  Transitive Incoming Chains: {report.IncomingChains.Count}, Outgoing Chains: {report.OutgoingChains.Count}");
            if (report.ModifyImpact != null) sb.AppendLine($"  Modify Impact: {report.ModifyImpact.Guidance}");
            if (report.DeleteImpact != null) sb.AppendLine($"  Delete Impact: {report.DeleteImpact.Guidance}");
            return sb.ToString();
        }

        public static void ExportPlainText(AssetProvenanceReport report, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(report);
            EnsureParentDirectory(outputPath);
            File.WriteAllText(outputPath, ToPlainText(report), Utf8NoBom);
        }

        private static List<ProvenanceDependencyChain> BuildIncomingChains(
            AssetDependencyGraph graph,
            int targetNodeId,
            Dictionary<int, CachedNodeDisplay> displayCache,
            out List<string> rootAnchors,
            CancellationToken ct)
        {
            var compact = graph.CompactGraph;
            int nodeCount = compact.NodeCount;
            rootAnchors = new List<string>();
            if (nodeCount == 0)
            {
                return new List<ProvenanceDependencyChain>(0);
            }

            int[]? parentEdgeIds = null;
            int[]? parentNodeIds = null;

            try
            {
                parentEdgeIds = ArrayPool<int>.Shared.Rent(nodeCount);
                parentNodeIds = ArrayPool<int>.Shared.Rent(nodeCount);

                var filter = CompactEdgeFilter.ProvenAndCircular;
                ReadOnlySpan<int> start = stackalloc int[1] { targetNodeId };
                var reachedBitSet = CompactGraphAlgorithms.FindShortestPathsToAll(
                    compact,
                    start,
                    GraphTraversalDirection.Incoming,
                    in filter,
                    parentEdgeIds,
                    parentNodeIds,
                    distances: null,
                    maxDepth: int.MaxValue,
                    includeStartNodes: false,
                    cancellationToken: ct);

                if (reachedBitSet.IsEmpty)
                {
                    return new List<ProvenanceDependencyChain>(0);
                }

                var reachedNodes = new List<int>(reachedBitSet.Count);
                reachedBitSet.CopySetBitsTo(reachedNodes);

                var chains = new List<ProvenanceDependencyChain>(reachedNodes.Count);
                var targetDisplay = GetOrCacheNodeDisplay(graph, displayCache, targetNodeId).ShortLabel;
                var edgePathScratch = new List<int>(16);
                var sb = new StringBuilder(160);

                for (int i = 0; i < reachedNodes.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int consumerNodeId = reachedNodes[i];
                    edgePathScratch.Clear();
                    CompactGraphAlgorithms.ReconstructEdgePath(
                        compact,
                        consumerNodeId,
                        parentEdgeIds,
                        parentNodeIds,
                        edgePathScratch);

                    if (edgePathScratch.Count == 0)
                    {
                        continue;
                    }

                    var steps = new ProvenanceChainStep[edgePathScratch.Count];
                    sb.Clear();
                    for (int s = 0; s < edgePathScratch.Count; s++)
                    {
                        int edgeId = edgePathScratch[edgePathScratch.Count - 1 - s];
                        ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                        var srcDisplay = GetOrCacheNodeDisplay(graph, displayCache, edge.SourceNode);
                        string rel = graph.FormatEdgeRelationLabel(in edge);
                        steps[s] = new ProvenanceChainStep
                        {
                            AssetKey = srcDisplay.AssetKey,
                            Name = srcDisplay.Name,
                            AssetType = srcDisplay.AssetType,
                            TypeName = srcDisplay.TypeName,
                            RelationLabel = rel,
                            EvidenceKind = edge.EvidenceKind.ToString()
                        };

                        sb.Append(srcDisplay.Name)
                            .Append(" [")
                            .Append(srcDisplay.TypeName)
                            .Append("] --(")
                            .Append(rel)
                            .Append(")--> ");
                    }
                    sb.Append(targetDisplay);

                    bool isRoot = true;
                    var consumerIncoming = compact.GetIncomingEdgeIds(consumerNodeId);
                    for (int e = 0; e < consumerIncoming.Length; e++)
                    {
                        if (compact.GetEdge(consumerIncoming[e]).Matches(in filter))
                        {
                            isRoot = false;
                            break;
                        }
                    }

                    if (isRoot)
                    {
                        rootAnchors.Add(GetOrCacheNodeDisplay(graph, displayCache, consumerNodeId).ShortLabel);
                    }

                    chains.Add(new ProvenanceDependencyChain
                    {
                        Direction = "Incoming",
                        HopCount = steps.Length,
                        Steps = steps,
                        Summary = sb.ToString()
                    });
                }

                rootAnchors.Sort(StringComparer.Ordinal);
                chains.Sort(static (a, b) =>
                {
                    int cmp = a.HopCount.CompareTo(b.HopCount);
                    return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Summary, b.Summary);
                });
                return chains;
            }
            finally
            {
                if (parentEdgeIds != null) ArrayPool<int>.Shared.Return(parentEdgeIds, clearArray: false);
                if (parentNodeIds != null) ArrayPool<int>.Shared.Return(parentNodeIds, clearArray: false);
            }
        }

        private static List<ProvenanceDependencyChain> BuildOutgoingChains(
            AssetDependencyGraph graph,
            int sourceNodeId,
            Dictionary<int, CachedNodeDisplay> displayCache,
            CancellationToken ct)
        {
            var compact = graph.CompactGraph;
            int nodeCount = compact.NodeCount;
            if (nodeCount == 0)
            {
                return new List<ProvenanceDependencyChain>(0);
            }

            int[]? parentEdgeIds = null;
            int[]? parentNodeIds = null;

            try
            {
                parentEdgeIds = ArrayPool<int>.Shared.Rent(nodeCount);
                parentNodeIds = ArrayPool<int>.Shared.Rent(nodeCount);

                ReadOnlySpan<int> start = stackalloc int[1] { sourceNodeId };
                var reachedBitSet = CompactGraphAlgorithms.FindShortestPathsToAll(
                    compact,
                    start,
                    GraphTraversalDirection.Outgoing,
                    in OutgoingTraversalStrictFilter,
                    parentEdgeIds,
                    parentNodeIds,
                    distances: null,
                    maxDepth: int.MaxValue,
                    includeStartNodes: false,
                    cancellationToken: ct);

                if (reachedBitSet.IsEmpty)
                {
                    return new List<ProvenanceDependencyChain>(0);
                }

                var reachedNodes = new List<int>(reachedBitSet.Count);
                reachedBitSet.CopySetBitsTo(reachedNodes);

                var chains = new List<ProvenanceDependencyChain>(reachedNodes.Count);
                var sourceDisplay = GetOrCacheNodeDisplay(graph, displayCache, sourceNodeId).ShortLabel;
                var edgePathScratch = new List<int>(16);
                var sb = new StringBuilder(160);

                for (int i = 0; i < reachedNodes.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int depNodeId = reachedNodes[i];
                    edgePathScratch.Clear();
                    CompactGraphAlgorithms.ReconstructEdgePath(
                        compact,
                        depNodeId,
                        parentEdgeIds,
                        parentNodeIds,
                        edgePathScratch);

                    if (edgePathScratch.Count == 0)
                    {
                        continue;
                    }

                    var steps = new ProvenanceChainStep[edgePathScratch.Count];
                    sb.Clear();
                    sb.Append(sourceDisplay);
                    for (int s = 0; s < edgePathScratch.Count; s++)
                    {
                        int edgeId = edgePathScratch[s];
                        ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                        var tgtDisplay = GetOrCacheNodeDisplay(graph, displayCache, edge.TargetNode);
                        string rel = graph.FormatEdgeRelationLabel(in edge);
                        steps[s] = new ProvenanceChainStep
                        {
                            AssetKey = tgtDisplay.AssetKey,
                            Name = tgtDisplay.Name,
                            AssetType = tgtDisplay.AssetType,
                            TypeName = tgtDisplay.TypeName,
                            RelationLabel = rel,
                            EvidenceKind = edge.EvidenceKind.ToString()
                        };

                        sb.Append(" --(")
                            .Append(rel)
                            .Append(")--> ")
                            .Append(tgtDisplay.Name)
                            .Append(" [")
                            .Append(tgtDisplay.TypeName)
                            .Append(']');
                    }

                    chains.Add(new ProvenanceDependencyChain
                    {
                        Direction = "Outgoing",
                        HopCount = steps.Length,
                        Steps = steps,
                        Summary = sb.ToString()
                    });
                }

                chains.Sort(static (a, b) =>
                {
                    int cmp = a.HopCount.CompareTo(b.HopCount);
                    return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Summary, b.Summary);
                });
                return chains;
            }
            finally
            {
                if (parentEdgeIds != null) ArrayPool<int>.Shared.Return(parentEdgeIds, clearArray: false);
                if (parentNodeIds != null) ArrayPool<int>.Shared.Return(parentNodeIds, clearArray: false);
            }
        }

        private static CachedNodeDisplay GetOrCacheNodeDisplay(
            AssetDependencyGraph graph,
            Dictionary<int, CachedNodeDisplay> cache,
            int nodeId)
        {
            if (cache.TryGetValue(nodeId, out var existing))
            {
                return existing;
            }

            graph.GetNodeSummary(nodeId, out var key, out string rawName, out var type);
            string typeName = AssetItem.GetCachedTypeString(type);
            string name = !string.IsNullOrWhiteSpace(rawName) ? rawName : $"{typeName} ({key.PathId})";
            var display = new CachedNodeDisplay(
                key.FormattedKey,
                name,
                type,
                typeName,
                $"{name} [{typeName}]");
            cache[nodeId] = display;
            return display;
        }

        private static ProvenanceChainStep BuildSqliteStep(AssetReferenceItem r)
        {
            string typeName = !string.IsNullOrWhiteSpace(r.TypeName)
                ? r.TypeName
                : (!r.IsResolved && r.ResolutionStatus != AssetReferenceResolutionStatus.Resolved
                    ? r.ResolutionStatus.ToString()
                    : AssetItem.GetCachedTypeString(r.AssetType));
            string assetKey = !string.IsNullOrWhiteSpace(r.SerializedFileName)
                ? $"{SanitizeFileName(r.SerializedFileName)}#{r.PathId}"
                : (!string.IsNullOrWhiteSpace(r.AssetUniqueId) ? r.AssetUniqueId : "<unresolved>");
            string evidenceKind = r.EvidenceKind != AssetReferenceEvidenceKind.Unknown
                ? r.EvidenceKind.ToString()
                : "SQLiteSemanticIndex";

            return new ProvenanceChainStep
            {
                AssetKey = assetKey,
                Name = r.Name,
                AssetType = r.AssetType,
                TypeName = typeName,
                RelationLabel = r.Relation,
                EvidenceKind = evidenceKind
            };
        }

        private static string FormatSqliteStatusTag(AssetReferenceItem r)
        {
            if (r.ResolutionStatus != AssetReferenceResolutionStatus.Resolved)
            {
                return $" | {r.ResolutionStatus}";
            }

            if (r.EvidenceKind == AssetReferenceEvidenceKind.Heuristic)
            {
                return " | Heuristic";
            }

            return !r.IsResolved ? " | Unresolved" : string.Empty;
        }

        private static ProvenanceImpactSummary ToImpactSummary(AssetImpactReport report)
        {
            return new ProvenanceImpactSummary
            {
                Operation = report.Operation,
                ProvenDirectConsumerCount = report.ProvenDirectConsumers.Count,
                ProvenTransitiveConsumerCount = report.ProvenTransitiveConsumers.Count,
                AffectedExternalFileCount = report.AffectedExternalFiles.Count,
                WarningCount = report.AmbiguousOrBrokenWarnings.Count,
                AffectedExternalFiles = report.AffectedExternalFiles,
                DirectRewriteFiles = report.DirectReferenceFilesRequiringRewrite,
                Warnings = report.AmbiguousOrBrokenWarnings.Select(static w => $"[{w.Kind}] {w.Message}").ToList(),
                Guidance = report.OperationGuidance
            };
        }

        private static string BuildExistenceReason(
            string displayName,
            string typeName,
            string containerPath,
            string bundleFile,
            int directConsumerCount,
            int transitiveConsumerCount,
            List<string> rootAnchors)
        {
            var sb = new StringBuilder(256);
            sb.Append($"'{displayName}' ({typeName}) is stored in '{(string.IsNullOrEmpty(bundleFile) ? "unknown" : bundleFile)}'");
            if (!string.IsNullOrWhiteSpace(containerPath))
            {
                sb.Append($" under container path '{containerPath}'");
            }
            sb.Append('.');

            if (directConsumerCount > 0)
            {
                sb.Append($" It is referenced directly by {directConsumerCount.ToString("N0", CultureInfo.InvariantCulture)} asset(s) and transitively by {transitiveConsumerCount.ToString("N0", CultureInfo.InvariantCulture)} asset(s).");
                if (rootAnchors.Count > 0)
                {
                    var sampleRoots = rootAnchors.Take(5);
                    sb.Append($" Root anchor(s): {string.Join(", ", sampleRoots)}{(rootAnchors.Count > 5 ? $" (+{rootAnchors.Count - 5} more)" : string.Empty)}.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(containerPath))
            {
                sb.Append(" It has no incoming PPtr consumers in the active scope and is retained as an explicitly registered container/bundle entry.");
            }
            else
            {
                sb.Append(" It has no incoming PPtr consumers in the active scope (root object or unreferenced orphan).");
            }

            return sb.ToString();
        }

        private static int CompareSteps(ProvenanceChainStep a, ProvenanceChainStep b)
        {
            int cmp = StringComparer.Ordinal.Compare(a.AssetKey, b.AssetKey);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.RelationLabel, b.RelationLabel);
        }

        private static PortableSnapshotAssetEntry? FindSnapshotAssetIndexed(
            Dictionary<long, List<PortableSnapshotAssetEntry>> index,
            string relFile,
            string sfName,
            long pathId)
        {
            if (!index.TryGetValue(pathId, out var candidates))
            {
                return null;
            }

            PortableSnapshotAssetEntry? fallback = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var a = candidates[i];
                if (!string.IsNullOrEmpty(relFile) && string.Equals(a.RelativeFilePath, relFile, StringComparison.OrdinalIgnoreCase))
                {
                    return a;
                }

                if (!string.IsNullOrEmpty(sfName) && string.Equals(a.SerializedFileName, sfName, StringComparison.OrdinalIgnoreCase))
                {
                    fallback = a;
                }
            }

            return fallback;
        }

        private static PortableSnapshotAssetEntry? FindSnapshotAsset(
            PortableBuildSnapshot snapshot,
            string relFile,
            string sfName,
            long pathId)
        {
            PortableSnapshotAssetEntry? fallback = null;
            for (int i = 0; i < snapshot.Assets.Count; i++)
            {
                var a = snapshot.Assets[i];
                if (a.PathId != pathId)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(relFile) && string.Equals(a.RelativeFilePath, relFile, StringComparison.OrdinalIgnoreCase))
                {
                    return a;
                }

                if (!string.IsNullOrEmpty(sfName) && string.Equals(a.SerializedFileName, sfName, StringComparison.OrdinalIgnoreCase))
                {
                    fallback = a;
                }
            }

            return fallback;
        }

        private static SerializedFile? FindMatchingSerializedFile(
            IReadOnlyList<SerializedFile>? loadedFiles,
            AssetDependencyGraph graph,
            ScopedAssetKey key,
            string sfName)
        {
            if (loadedFiles == null || loadedFiles.Count == 0)
            {
                return null;
            }

            for (int i = 0; i < loadedFiles.Count; i++)
            {
                var sf = loadedFiles[i];
                if (sf != null && string.Equals(graph.GetFileScopeKey(sf), key.FileScopeKey, ScopedAssetKey.ScopeComparison))
                {
                    return sf;
                }
            }

            if (!string.IsNullOrEmpty(sfName))
            {
                for (int i = 0; i < loadedFiles.Count; i++)
                {
                    var sf = loadedFiles[i];
                    if (sf != null && string.Equals(SanitizeFileName(sf.fileName), sfName, StringComparison.OrdinalIgnoreCase))
                    {
                        return sf;
                    }
                }
            }

            return null;
        }

        private static string SanitizePortablePath(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            return AssetSemanticDiffService.SanitizeReportLabel(value);
        }

        private static string SanitizeFileName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string normalized = value.Trim().Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        private static string SanitizeExternalResourcePath(string? sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return string.Empty;
            }

            string normalized = sourcePath.Trim().Replace('\\', '/');
            const string archivePrefix = "archive:/";
            if (normalized.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring(archivePrefix.Length);
            }

            if (Path.IsPathRooted(normalized) || normalized.Contains(":/", StringComparison.Ordinal))
            {
                int slash = normalized.LastIndexOf('/');
                return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
            }

            return normalized;
        }

        private static void EnsureParentDirectory(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(filePath));
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }
}
