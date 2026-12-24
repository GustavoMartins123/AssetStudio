#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio.Indexing.Graph;

namespace AssetStudio.Analysis;

public enum ImpactOperationKind
{
    Modify = 0,
    Replace = 1,
    Remove = 2,
    ChangeIdentity = 3
}

public enum ImpactWarningKind
{
    TargetNotFound = 0,
    AmbiguousReference = 1,
    MissingDependency = 2,
    IncompatibleReference = 3,
    CircularReference = 4,
    DanglingReferenceRisk = 5,
    IdentityRemapRequired = 6
}

public sealed class AssetImpactWarning
{
    public ImpactWarningKind Kind { get; init; }
    public ScopedAssetKey? Source { get; init; }
    public ScopedAssetKey? Target { get; init; }
    public string RelationLabel { get; init; } = string.Empty;
    public string ExternalFileName { get; init; } = string.Empty;
    public IReadOnlyList<ScopedAssetKey> CandidateTargets { get; init; } = Array.Empty<ScopedAssetKey>();
    public string Message { get; init; } = string.Empty;
}

public sealed class AssetImpactReport
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter(),
            new ScopedAssetKeyJsonConverter()
        }
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        Converters =
        {
            new JsonStringEnumConverter(),
            new ScopedAssetKeyJsonConverter()
        }
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public ImpactOperationKind Operation { get; init; }
    public IReadOnlyList<ScopedAssetKey> Targets { get; init; } = Array.Empty<ScopedAssetKey>();
    public IReadOnlyList<AssetGraphNode> TargetNodes { get; init; } = Array.Empty<AssetGraphNode>();
    public IReadOnlyList<AssetGraphNode> ProvenDirectConsumers { get; init; } = Array.Empty<AssetGraphNode>();
    public IReadOnlyList<AssetGraphNode> ProvenTransitiveConsumers { get; init; } = Array.Empty<AssetGraphNode>();
    public IReadOnlyList<AssetDependencyEdge> HeuristicAssociations { get; init; } = Array.Empty<AssetDependencyEdge>();
    public IReadOnlyList<string> AffectedExternalFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DirectReferenceFilesRequiringRewrite { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AssetImpactWarning> AmbiguousOrBrokenWarnings { get; init; } = Array.Empty<AssetImpactWarning>();
    public IReadOnlyList<AssetGraphNode> SelectiveExportClosure { get; init; } = Array.Empty<AssetGraphNode>();
    public string OperationGuidance { get; init; } = string.Empty;

    public string ToSummaryString()
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Impact Analysis ({Operation}) for {Targets.Count} target(s):"));

        if (TargetNodes.Count > 0)
        {
            string targetNames = string.Join(
                ", ",
                TargetNodes.Select(static n => $"{(string.IsNullOrWhiteSpace(n.Name) ? n.Key.FormattedKey : n.Name)} ({n.Type})"));
            sb.AppendLine($"  Targets: {targetNames}");
        }

        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Proven direct consumers: {ProvenDirectConsumers.Count}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Proven transitive consumers: {ProvenTransitiveConsumers.Count}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Heuristic associations (unproven): {HeuristicAssociations.Count}"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Affected external files: {AffectedExternalFiles.Count}"));

        if (AffectedExternalFiles.Count > 0)
        {
            sb.AppendLine($"    Files: {string.Join(", ", AffectedExternalFiles)}");
        }

        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Selective export closure: {SelectiveExportClosure.Count} asset(s)"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Warnings (ambiguous/broken/operation): {AmbiguousOrBrokenWarnings.Count}"));

        for (int i = 0; i < AmbiguousOrBrokenWarnings.Count; i++)
        {
            var warning = AmbiguousOrBrokenWarnings[i];
            sb.AppendLine($"    - [{warning.Kind}] {warning.Message}");
        }

        if (!string.IsNullOrWhiteSpace(OperationGuidance))
        {
            sb.AppendLine($"  Guidance: {OperationGuidance}");
        }

        return sb.ToString().TrimEnd();
    }

    public string ToJson(bool indented = true)
    {
        return JsonSerializer.Serialize(this, indented ? IndentedJsonOptions : CompactJsonOptions);
    }
}

public static class AssetImpactAnalyzer
{
    private readonly record struct WarningDedupeKey(
        ImpactWarningKind Kind,
        int SourceNodeId,
        int TargetNodeId,
        int LabelId,
        int LabelSlotIndex,
        int ExternalNameId,
        int ReasonCode,
        bool IsClosureWarning);

    private readonly record struct HeuristicDedupeKey(
        int SourceNodeId,
        int TargetNodeId,
        int LabelId,
        int LabelSlotIndex);

    private sealed class SharedImpactComputation
    {
        public List<ScopedAssetKey> OrderedTargets { get; init; } = new();
        public List<AssetGraphNode> TargetNodes { get; init; } = new();
        public List<AssetGraphNode> ProvenDirectConsumers { get; init; } = new();
        public List<AssetGraphNode> ProvenTransitiveConsumers { get; init; } = new();
        public List<AssetDependencyEdge> HeuristicAssociations { get; init; } = new();
        public List<string> AffectedExternalFiles { get; init; } = new();
        public List<string> DirectRewriteFiles { get; init; } = new();
        public List<AssetImpactWarning> BaseWarnings { get; init; } = new();
        public List<AssetGraphNode> SelectiveExportClosure { get; init; } = new();
    }

    public static AssetImpactReport Analyze(
        AssetDependencyGraph graph,
        ScopedAssetKey target,
        ImpactOperationKind operation)
    {
        return Analyze(graph, new[] { target }, operation);
    }

    public static AssetImpactReport Analyze(
        AssetDependencyGraph graph,
        IEnumerable<ScopedAssetKey> targets,
        ImpactOperationKind operation)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(targets);

        var shared = ComputeShared(graph, targets);
        return BuildReportFromShared(shared, operation);
    }

    internal static void AnalyzeModifyAndRemove(
        AssetDependencyGraph graph,
        ScopedAssetKey target,
        out AssetImpactReport modifyReport,
        out AssetImpactReport removeReport)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var shared = ComputeShared(graph, new[] { target });
        modifyReport = BuildReportFromShared(shared, ImpactOperationKind.Modify);
        removeReport = BuildReportFromShared(shared, ImpactOperationKind.Remove);
    }

    private static AssetImpactReport BuildReportFromShared(SharedImpactComputation shared, ImpactOperationKind operation)
    {
        var warnings = shared.BaseWarnings;
        List<AssetImpactWarning>? operationWarnings = null;

        void AddOperationWarning(AssetImpactWarning warning)
        {
            if (operationWarnings == null)
            {
                operationWarnings = new List<AssetImpactWarning>(shared.BaseWarnings.Count + 1);
                operationWarnings.AddRange(shared.BaseWarnings);
            }
            operationWarnings.Add(warning);
        }

        string guidance = BuildOperationGuidanceAndWarnings(
            operation,
            shared.TargetNodes,
            shared.ProvenDirectConsumers,
            shared.ProvenTransitiveConsumers,
            shared.AffectedExternalFiles,
            shared.DirectRewriteFiles,
            AddOperationWarning);

        return new AssetImpactReport
        {
            SchemaVersion = AssetImpactReport.CurrentSchemaVersion,
            Operation = operation,
            Targets = shared.OrderedTargets,
            TargetNodes = shared.TargetNodes,
            ProvenDirectConsumers = shared.ProvenDirectConsumers,
            ProvenTransitiveConsumers = shared.ProvenTransitiveConsumers,
            HeuristicAssociations = shared.HeuristicAssociations,
            AffectedExternalFiles = shared.AffectedExternalFiles,
            DirectReferenceFilesRequiringRewrite = shared.DirectRewriteFiles,
            AmbiguousOrBrokenWarnings = operationWarnings ?? warnings,
            SelectiveExportClosure = shared.SelectiveExportClosure,
            OperationGuidance = guidance
        };
    }

    private static SharedImpactComputation ComputeShared(
        AssetDependencyGraph graph,
        IEnumerable<ScopedAssetKey> targets)
    {
        var orderedTargets = targets.Distinct().OrderBy(static k => k).ToList();
        var compact = graph.CompactGraph;
        int nodeCount = compact.NodeCount;

        var targetNodeIdsList = new List<int>(orderedTargets.Count);
        var targetNodes = new List<AssetGraphNode>(orderedTargets.Count);
        var targetScopeIds = new HashSet<int>();
        var warnings = new List<AssetImpactWarning>();
        var seenWarningKeys = new HashSet<WarningDedupeKey>();

        void AddWarning(in WarningDedupeKey dedupeKey, AssetImpactWarning warning)
        {
            if (seenWarningKeys.Add(dedupeKey))
            {
                warnings.Add(warning);
            }
        }

        PooledBitSet targetBits = default;
        PooledBitSet directConsumerBits = default;
        PooledBitSet impactedBits = default;

        try
        {
            targetBits = new PooledBitSet(nodeCount);
            for (int i = 0; i < orderedTargets.Count; i++)
            {
                var key = orderedTargets[i];
                if (graph.TryGetNodeId(key, out int nodeId))
                {
                    if (targetBits.TryAdd(nodeId))
                    {
                        targetNodeIdsList.Add(nodeId);
                        targetNodes.Add(graph.MaterializeNode(nodeId));
                        targetScopeIds.Add(graph.GetNodeScopeId(nodeId));
                    }
                }
                else
                {
                    AddWarning(
                        new WarningDedupeKey(ImpactWarningKind.TargetNotFound, -1, -(i + 1), -1, -1, -1, 0, false),
                        new AssetImpactWarning
                        {
                            Kind = ImpactWarningKind.TargetNotFound,
                            Target = key,
                            Message = $"Target asset '{key.FormattedKey}' was not found in the dependency graph."
                        });
                }
            }

            int[] targetNodeIds = targetNodeIdsList.Count == 0 ? Array.Empty<int>() : targetNodeIdsList.ToArray();

            directConsumerBits = new PooledBitSet(nodeCount);
            var directRewriteScopeIds = new HashSet<int>();
            for (int i = 0; i < targetNodeIds.Length; i++)
            {
                var incoming = compact.GetIncomingEdgeIds(targetNodeIds[i]);
                for (int e = 0; e < incoming.Length; e++)
                {
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(incoming[e]);
                    if (edge.IsProven && !targetBits.Contains(edge.SourceNode))
                    {
                        directConsumerBits.TryAdd(edge.SourceNode);
                        directRewriteScopeIds.Add(graph.GetNodeScopeId(edge.SourceNode));
                    }
                }
            }

            var provenFilter = CompactEdgeFilter.ProvenOnly;
            var provenTransitiveBitSet = CompactGraphAlgorithms.CollectTransitiveReachableBitSet(
                compact,
                targetNodeIds,
                GraphTraversalDirection.Incoming,
                in provenFilter,
                includeStartNodes: false);

            var closureBitSet = CompactGraphAlgorithms.CollectTransitiveReachableBitSet(
                compact,
                targetNodeIds,
                GraphTraversalDirection.Outgoing,
                in provenFilter,
                includeStartNodes: true);

            var directNodeIdBuffer = new List<int>(directConsumerBits.Count());
            directConsumerBits.CopySetBitsTo(directNodeIdBuffer);
            var provenDirectConsumers = new List<AssetGraphNode>(directNodeIdBuffer.Count);
            graph.AppendOrderedNodes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(directNodeIdBuffer), provenDirectConsumers);

            var transitiveNodeIdBuffer = new List<int>(provenTransitiveBitSet.Count);
            provenTransitiveBitSet.CopySetBitsTo(transitiveNodeIdBuffer);
            var provenTransitiveConsumers = new List<AssetGraphNode>(transitiveNodeIdBuffer.Count);
            graph.AppendOrderedNodes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(transitiveNodeIdBuffer), provenTransitiveConsumers);

            var closureNodeIdBuffer = new List<int>(closureBitSet.Count);
            closureBitSet.CopySetBitsTo(closureNodeIdBuffer);
            var selectiveExportClosure = new List<AssetGraphNode>(closureNodeIdBuffer.Count);
            graph.AppendOrderedNodes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(closureNodeIdBuffer), selectiveExportClosure);

            var affectedExternalScopeIds = new HashSet<int>();
            for (int i = 0; i < transitiveNodeIdBuffer.Count; i++)
            {
                int scopeId = graph.GetNodeScopeId(transitiveNodeIdBuffer[i]);
                if (!targetScopeIds.Contains(scopeId))
                {
                    affectedExternalScopeIds.Add(scopeId);
                }
            }

            var orderedAffectedExternalFiles = ResolveOrderedScopeKeys(graph, affectedExternalScopeIds);
            var orderedRewriteFiles = ResolveOrderedScopeKeys(graph, directRewriteScopeIds);

            impactedBits = new PooledBitSet(nodeCount);
            var impactedNodeIdBuffer = new List<int>(targetNodeIds.Length + transitiveNodeIdBuffer.Count);
            for (int i = 0; i < targetNodeIds.Length; i++)
            {
                int id = targetNodeIds[i];
                if (impactedBits.TryAdd(id))
                {
                    impactedNodeIdBuffer.Add(id);
                }
            }
            for (int i = 0; i < transitiveNodeIdBuffer.Count; i++)
            {
                int id = transitiveNodeIdBuffer[i];
                if (impactedBits.TryAdd(id))
                {
                    impactedNodeIdBuffer.Add(id);
                }
            }

            var heuristicEdgeIds = new List<int>();
            var seenHeuristics = new HashSet<HeuristicDedupeKey>();

            for (int i = 0; i < impactedNodeIdBuffer.Count; i++)
            {
                var incoming = compact.GetIncomingEdgeIds(impactedNodeIdBuffer[i]);
                for (int e = 0; e < incoming.Length; e++)
                {
                    int edgeId = incoming[e];
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                    if (edge.IsHeuristic
                        && seenHeuristics.Add(new HeuristicDedupeKey(edge.SourceNode, edge.TargetNode, edge.LabelId, edge.LabelSlotIndex)))
                    {
                        heuristicEdgeIds.Add(edgeId);
                    }
                }
            }

            for (int i = 0; i < targetNodeIds.Length; i++)
            {
                var outgoing = compact.GetOutgoingEdgeIds(targetNodeIds[i]);
                for (int e = 0; e < outgoing.Length; e++)
                {
                    int edgeId = outgoing[e];
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                    if (edge.IsHeuristic
                        && seenHeuristics.Add(new HeuristicDedupeKey(edge.SourceNode, edge.TargetNode, edge.LabelId, edge.LabelSlotIndex)))
                    {
                        heuristicEdgeIds.Add(edgeId);
                    }
                }
            }

            var heuristicAssociations = new List<AssetDependencyEdge>(heuristicEdgeIds.Count);
            for (int i = 0; i < heuristicEdgeIds.Count; i++)
            {
                heuristicAssociations.Add(graph.MaterializeEdge(heuristicEdgeIds[i]));
            }

            if (heuristicAssociations.Count > 1)
            {
                heuristicAssociations.Sort(static (a, b) =>
                {
                    int cmp = a.Source.CompareTo(b.Source);
                    if (cmp != 0) return cmp;
                    cmp = string.Compare(a.RelationLabel, b.RelationLabel, StringComparison.Ordinal);
                    if (cmp != 0) return cmp;
                    if (a.Target.HasValue && b.Target.HasValue)
                    {
                        return a.Target.Value.CompareTo(b.Target.Value);
                    }
                    return a.Target.HasValue.CompareTo(b.Target.HasValue);
                });
            }

            for (int i = 0; i < impactedNodeIdBuffer.Count; i++)
            {
                int nodeId = impactedNodeIdBuffer[i];
                ScopedAssetKey candidateKey = default;
                bool hasCandidateKey = false;

                var ambiguousIncoming = compact.GetAmbiguousIncomingEdgeIds(nodeId);
                for (int e = 0; e < ambiguousIncoming.Length; e++)
                {
                    int edgeId = ambiguousIncoming[e];
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                    var dedupe = new WarningDedupeKey(
                        ImpactWarningKind.AmbiguousReference,
                        edge.SourceNode,
                        nodeId,
                        edge.LabelId,
                        edge.LabelSlotIndex,
                        graph.GetEdgeExternalNameId(edgeId),
                        graph.GetEdgeReasonCode(edgeId),
                        IsClosureWarning: false);
                    if (!seenWarningKeys.Add(dedupe))
                    {
                        continue;
                    }

                    if (!hasCandidateKey)
                    {
                        candidateKey = graph.GetNodeKey(nodeId);
                        hasCandidateKey = true;
                    }

                    var srcKey = graph.GetNodeKey(edge.SourceNode);
                    string rel = graph.FormatEdgeRelationLabel(in edge);
                    string extFile = graph.FormatEdgeExternalFileName(edgeId);
                    var candKeys = graph.MaterializeAmbiguousCandidates(edge.AuxIndex);

                    warnings.Add(new AssetImpactWarning
                    {
                        Kind = ImpactWarningKind.AmbiguousReference,
                        Source = srcKey,
                        Target = candidateKey,
                        RelationLabel = rel,
                        ExternalFileName = extFile,
                        CandidateTargets = candKeys,
                        Message = $"Ambiguous incoming reference from '{srcKey.FormattedKey}' via '{rel}' ({extFile}) has candidate '{candidateKey.FormattedKey}'; impact cannot be proven unambiguously."
                    });
                }

                var incoming = compact.GetIncomingEdgeIds(nodeId);
                for (int e = 0; e < incoming.Length; e++)
                {
                    int edgeId = incoming[e];
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                    if (edge.ResolutionStatus is not (CompactResolutionStatus.Incompatible or CompactResolutionStatus.Circular))
                    {
                        continue;
                    }

                    var kind = edge.ResolutionStatus == CompactResolutionStatus.Incompatible
                        ? ImpactWarningKind.IncompatibleReference
                        : ImpactWarningKind.CircularReference;
                    var dedupe = new WarningDedupeKey(
                        kind,
                        edge.SourceNode,
                        edge.TargetNode,
                        edge.LabelId,
                        edge.LabelSlotIndex,
                        graph.GetEdgeExternalNameId(edgeId),
                        graph.GetEdgeReasonCode(edgeId),
                        IsClosureWarning: false);
                    if (!seenWarningKeys.Add(dedupe))
                    {
                        continue;
                    }

                    warnings.Add(new AssetImpactWarning
                    {
                        Kind = kind,
                        Source = graph.GetNodeKey(edge.SourceNode),
                        Target = edge.TargetNode >= 0 ? graph.GetNodeKey(edge.TargetNode) : null,
                        RelationLabel = graph.FormatEdgeRelationLabel(in edge),
                        ExternalFileName = graph.FormatEdgeExternalFileName(edgeId),
                        Message = graph.FormatEdgeReason(edgeId)
                    });
                }
            }

            for (int i = 0; i < closureNodeIdBuffer.Count; i++)
            {
                int nodeId = closureNodeIdBuffer[i];
                var outgoing = compact.GetOutgoingEdgeIds(nodeId);
                for (int e = 0; e < outgoing.Length; e++)
                {
                    int edgeId = outgoing[e];
                    ref readonly CompactEdgeRecord edge = ref compact.GetEdge(edgeId);
                    if (edge.ResolutionStatus == CompactResolutionStatus.Resolved)
                    {
                        continue;
                    }

                    var kind = edge.ResolutionStatus switch
                    {
                        CompactResolutionStatus.Missing => ImpactWarningKind.MissingDependency,
                        CompactResolutionStatus.Ambiguous => ImpactWarningKind.AmbiguousReference,
                        CompactResolutionStatus.Incompatible => ImpactWarningKind.IncompatibleReference,
                        CompactResolutionStatus.Circular => ImpactWarningKind.CircularReference,
                        _ => ImpactWarningKind.MissingDependency
                    };
                    var dedupe = new WarningDedupeKey(
                        kind,
                        edge.SourceNode,
                        edge.TargetNode,
                        edge.LabelId,
                        edge.LabelSlotIndex,
                        graph.GetEdgeExternalNameId(edgeId),
                        graph.GetEdgeReasonCode(edgeId),
                        IsClosureWarning: true);
                    if (!seenWarningKeys.Add(dedupe))
                    {
                        continue;
                    }

                    var srcKey = graph.GetNodeKey(edge.SourceNode);
                    string rel = graph.FormatEdgeRelationLabel(in edge);
                    string reason = graph.FormatEdgeReason(edgeId);
                    var candKeys = edge.HasAmbiguousCandidates
                        ? graph.MaterializeAmbiguousCandidates(edge.AuxIndex)
                        : Array.Empty<ScopedAssetKey>();

                    warnings.Add(new AssetImpactWarning
                    {
                        Kind = kind,
                        Source = srcKey,
                        Target = edge.TargetNode >= 0 ? graph.GetNodeKey(edge.TargetNode) : null,
                        RelationLabel = rel,
                        ExternalFileName = graph.FormatEdgeExternalFileName(edgeId),
                        CandidateTargets = candKeys,
                        Message = $"Selective export closure node '{srcKey.FormattedKey}' has {edge.ResolutionStatus} dependency '{rel}': {reason}"
                    });
                }
            }

            return new SharedImpactComputation
            {
                OrderedTargets = orderedTargets,
                TargetNodes = targetNodes,
                ProvenDirectConsumers = provenDirectConsumers,
                ProvenTransitiveConsumers = provenTransitiveConsumers,
                HeuristicAssociations = heuristicAssociations,
                AffectedExternalFiles = orderedAffectedExternalFiles,
                DirectRewriteFiles = orderedRewriteFiles,
                BaseWarnings = warnings,
                SelectiveExportClosure = selectiveExportClosure
            };
        }
        finally
        {
            targetBits.Dispose();
            directConsumerBits.Dispose();
            impactedBits.Dispose();
        }
    }

    private static List<string> ResolveOrderedScopeKeys(AssetDependencyGraph graph, HashSet<int> scopeIds)
    {
        if (scopeIds.Count == 0)
        {
            return new List<string>(0);
        }

        var result = new List<string>(scopeIds.Count);
        foreach (int scopeId in scopeIds)
        {
            result.Add(graph.GetScopeKey(scopeId));
        }
        result.Sort(ScopedAssetKey.ScopeComparer);
        return result;
    }

    private static string BuildOperationGuidanceAndWarnings(
        ImpactOperationKind operation,
        List<AssetGraphNode> targetNodes,
        List<AssetGraphNode> directConsumers,
        List<AssetGraphNode> transitiveConsumers,
        List<string> affectedExternalFiles,
        List<string> directRewriteFiles,
        Action<AssetImpactWarning> addWarning)
    {
        switch (operation)
        {
            case ImpactOperationKind.Modify:
                return directConsumers.Count == 0
                    ? "No proven consumers reference the target asset(s); in-place payload modification is isolated."
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"In-place modification preserves PPtr identity and affects {directConsumers.Count} proven direct consumer(s) and {transitiveConsumers.Count} proven transitive consumer(s) across {affectedExternalFiles.Count} external file(s).");

            case ImpactOperationKind.Replace:
                return directConsumers.Count == 0
                    ? "No proven consumers reference the target asset(s); replacement is isolated."
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"Replacement must preserve ClassID/type compatibility for {directConsumers.Count} proven direct consumer(s) ({transitiveConsumers.Count} transitive) across {affectedExternalFiles.Count} external file(s).");

            case ImpactOperationKind.Remove:
                if (directConsumers.Count > 0)
                {
                    addWarning(new AssetImpactWarning
                    {
                        Kind = ImpactWarningKind.DanglingReferenceRisk,
                        Message = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Removing {targetNodes.Count} target asset(s) will leave dangling PPtr references in {directConsumers.Count} proven direct consumer(s) across {directRewriteFiles.Count} file(s).")
                    });
                }

                return directConsumers.Count == 0
                    ? "No proven consumers reference the target asset(s); removal leaves no proven dangling references."
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"Removal breaks {directConsumers.Count} direct consumer(s) and impacts {transitiveConsumers.Count} transitive consumer(s); update or remove consumers in {directRewriteFiles.Count} file(s) before deleting.");

            case ImpactOperationKind.ChangeIdentity:
                if (directConsumers.Count > 0)
                {
                    addWarning(new AssetImpactWarning
                    {
                        Kind = ImpactWarningKind.IdentityRemapRequired,
                        Message = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Changing FileScopeKey or PathID invalidates serialized PPtrs in {directConsumers.Count} proven direct consumer(s); remap m_FileID/m_PathID (and m_Externals if moved) in {directRewriteFiles.Count} file(s).")
                    });
                }

                return directConsumers.Count == 0
                    ? "No proven consumers reference the target asset(s); identity change requires no PPtr remapping."
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"Identity change requires remapping serialized PPtr references in {directConsumers.Count} direct consumer(s) across {directRewriteFiles.Count} file(s) ({affectedExternalFiles.Count} external file(s) impacted).");

            default:
                return string.Empty;
        }
    }
}
