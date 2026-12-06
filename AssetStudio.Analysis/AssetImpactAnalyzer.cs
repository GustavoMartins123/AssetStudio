using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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

        var orderedTargets = targets.Distinct().OrderBy(static k => k).ToList();
        var targetSet = new HashSet<ScopedAssetKey>(orderedTargets);

        var targetNodes = new List<AssetGraphNode>(orderedTargets.Count);
        var targetFileScopes = new HashSet<string>(ScopedAssetKey.ScopeComparer);
        var warnings = new List<AssetImpactWarning>();
        var seenWarnings = new HashSet<string>(StringComparer.Ordinal);

        void AddWarning(AssetImpactWarning warning)
        {
            string dedupeKey = $"{warning.Kind}|{warning.Source?.FormattedKey}|{warning.Target?.FormattedKey}|{warning.RelationLabel}|{warning.ExternalFileName}|{warning.Message}";
            if (seenWarnings.Add(dedupeKey))
            {
                warnings.Add(warning);
            }
        }

        for (int i = 0; i < orderedTargets.Count; i++)
        {
            var key = orderedTargets[i];
            if (graph.TryGetNode(key, out var node) && node != null)
            {
                targetNodes.Add(node);
                targetFileScopes.Add(node.Key.FileScopeKey);
            }
            else
            {
                AddWarning(new AssetImpactWarning
                {
                    Kind = ImpactWarningKind.TargetNotFound,
                    Target = key,
                    Message = $"Target asset '{key.FormattedKey}' was not found in the dependency graph."
                });
            }
        }

        // 1. Proven direct consumers (strictly IsProven == true; never heuristic, never ambiguous)
        var provenDirectKeys = new HashSet<ScopedAssetKey>();
        var directRewriteFileScopes = new HashSet<string>(ScopedAssetKey.ScopeComparer);

        for (int i = 0; i < targetNodes.Count; i++)
        {
            var targetKey = targetNodes[i].Key;
            var incoming = graph.GetIncomingEdgesRaw(targetKey);
            for (int e = 0; e < incoming.Count; e++)
            {
                var edge = incoming[e];
                if (edge.IsProven && !targetSet.Contains(edge.Source))
                {
                    provenDirectKeys.Add(edge.Source);
                    directRewriteFileScopes.Add(edge.Source.FileScopeKey);
                }
            }
        }

        // 2. Proven transitive consumers (strictly BFS along edge.IsProven == true, cycle-safe)
        var provenTransitiveKeys = new HashSet<ScopedAssetKey>();
        var reverseVisited = new HashSet<ScopedAssetKey>(targetSet);
        var reverseQueue = new Queue<ScopedAssetKey>();
        for (int i = 0; i < targetNodes.Count; i++)
        {
            reverseQueue.Enqueue(targetNodes[i].Key);
        }

        while (reverseQueue.Count > 0)
        {
            var current = reverseQueue.Dequeue();
            var incoming = graph.GetIncomingEdgesRaw(current);
            for (int e = 0; e < incoming.Count; e++)
            {
                var edge = incoming[e];
                if (!edge.IsProven)
                {
                    continue;
                }

                if (reverseVisited.Add(edge.Source))
                {
                    provenTransitiveKeys.Add(edge.Source);
                    reverseQueue.Enqueue(edge.Source);
                }
            }
        }

        var provenDirectConsumers = ResolveOrderedNodes(graph, provenDirectKeys);
        var provenTransitiveConsumers = ResolveOrderedNodes(graph, provenTransitiveKeys);

        // 3. Selective export closure (target nodes + all proven transitive forward dependencies, cycle-safe)
        var closureKeys = new HashSet<ScopedAssetKey>();
        var forwardQueue = new Queue<ScopedAssetKey>();
        for (int i = 0; i < targetNodes.Count; i++)
        {
            if (closureKeys.Add(targetNodes[i].Key))
            {
                forwardQueue.Enqueue(targetNodes[i].Key);
            }
        }

        while (forwardQueue.Count > 0)
        {
            var current = forwardQueue.Dequeue();
            var outgoing = graph.GetOutgoingEdgesRaw(current);
            for (int e = 0; e < outgoing.Count; e++)
            {
                var edge = outgoing[e];
                if (!edge.IsProven || !edge.Target.HasValue)
                {
                    continue;
                }

                if (closureKeys.Add(edge.Target.Value))
                {
                    forwardQueue.Enqueue(edge.Target.Value);
                }
            }
        }

        var selectiveExportClosure = ResolveOrderedNodes(graph, closureKeys);

        // 4. Affected external files (distinct file scopes outside target file scopes containing proven consumers)
        var affectedExternalFileScopes = new HashSet<string>(ScopedAssetKey.ScopeComparer);
        for (int i = 0; i < provenTransitiveConsumers.Count; i++)
        {
            var scope = provenTransitiveConsumers[i].Key.FileScopeKey;
            if (!targetFileScopes.Contains(scope))
            {
                affectedExternalFileScopes.Add(scope);
            }
        }

        // Also include external files required by selective export closure if modifying/replacing/changing identity?
        // Keep AffectedExternalFiles strictly focused on external files impacted by consumers that require updates.
        var orderedAffectedExternalFiles = affectedExternalFileScopes
            .OrderBy(static s => s, ScopedAssetKey.ScopeComparer)
            .ToList();

        var orderedRewriteFiles = directRewriteFileScopes
            .OrderBy(static s => s, ScopedAssetKey.ScopeComparer)
            .ToList();

        // 5. Strictly separate HeuristicMatch associations (never mixed into proven consumers)
        var impactedScopeKeys = new HashSet<ScopedAssetKey>(targetSet);
        impactedScopeKeys.UnionWith(provenTransitiveKeys);

        var heuristicAssociations = new List<AssetDependencyEdge>();
        var seenHeuristics = new HashSet<(ScopedAssetKey Source, ScopedAssetKey? Target, string Relation)>();

        foreach (var key in impactedScopeKeys)
        {
            var incoming = graph.GetIncomingEdgesRaw(key);
            for (int e = 0; e < incoming.Count; e++)
            {
                var edge = incoming[e];
                if (edge.EvidenceKind == DependencyEvidenceKind.HeuristicMatch
                    && seenHeuristics.Add((edge.Source, edge.Target, edge.RelationLabel)))
                {
                    heuristicAssociations.Add(edge);
                }
            }
        }

        for (int i = 0; i < targetNodes.Count; i++)
        {
            var outgoing = graph.GetOutgoingEdgesRaw(targetNodes[i].Key);
            for (int e = 0; e < outgoing.Count; e++)
            {
                var edge = outgoing[e];
                if (edge.EvidenceKind == DependencyEvidenceKind.HeuristicMatch
                    && seenHeuristics.Add((edge.Source, edge.Target, edge.RelationLabel)))
                {
                    heuristicAssociations.Add(edge);
                }
            }
        }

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

        // 6. Ambiguous and broken edge warnings touching targets, consumers, or selective export closure
        foreach (var key in impactedScopeKeys)
        {
            var ambiguousEdges = graph.GetAmbiguousEdgesForCandidate(key);
            for (int e = 0; e < ambiguousEdges.Count; e++)
            {
                var edge = ambiguousEdges[e];
                AddWarning(new AssetImpactWarning
                {
                    Kind = ImpactWarningKind.AmbiguousReference,
                    Source = edge.Source,
                    Target = key,
                    RelationLabel = edge.RelationLabel,
                    ExternalFileName = edge.ExternalFileName,
                    CandidateTargets = edge.CandidateTargets,
                    Message = $"Ambiguous incoming reference from '{edge.Source.FormattedKey}' via '{edge.RelationLabel}' ({edge.ExternalFileName}) has candidate '{key.FormattedKey}'; impact cannot be proven unambiguously."
                });
            }

            var incoming = graph.GetIncomingEdgesRaw(key);
            for (int e = 0; e < incoming.Count; e++)
            {
                var edge = incoming[e];
                if (edge.ResolutionStatus is DependencyResolutionStatus.Incompatible or DependencyResolutionStatus.Circular)
                {
                    AddWarning(new AssetImpactWarning
                    {
                        Kind = edge.ResolutionStatus == DependencyResolutionStatus.Incompatible
                            ? ImpactWarningKind.IncompatibleReference
                            : ImpactWarningKind.CircularReference,
                        Source = edge.Source,
                        Target = edge.Target,
                        RelationLabel = edge.RelationLabel,
                        ExternalFileName = edge.ExternalFileName,
                        Message = edge.Reason
                    });
                }
            }
        }

        foreach (var closureKey in closureKeys)
        {
            var outgoing = graph.GetOutgoingEdgesRaw(closureKey);
            for (int e = 0; e < outgoing.Count; e++)
            {
                var edge = outgoing[e];
                if (edge.ResolutionStatus == DependencyResolutionStatus.Resolved)
                {
                    continue;
                }

                AddWarning(new AssetImpactWarning
                {
                    Kind = edge.ResolutionStatus switch
                    {
                        DependencyResolutionStatus.Missing => ImpactWarningKind.MissingDependency,
                        DependencyResolutionStatus.Ambiguous => ImpactWarningKind.AmbiguousReference,
                        DependencyResolutionStatus.Incompatible => ImpactWarningKind.IncompatibleReference,
                        DependencyResolutionStatus.Circular => ImpactWarningKind.CircularReference,
                        _ => ImpactWarningKind.MissingDependency
                    },
                    Source = edge.Source,
                    Target = edge.Target,
                    RelationLabel = edge.RelationLabel,
                    ExternalFileName = edge.ExternalFileName,
                    CandidateTargets = edge.CandidateTargets,
                    Message = $"Selective export closure node '{edge.Source.FormattedKey}' has {edge.ResolutionStatus} dependency '{edge.RelationLabel}': {edge.Reason}"
                });
            }
        }

        // 7. Operation-specific warnings and actionable guidance
        string guidance = BuildOperationGuidanceAndWarnings(
            operation,
            targetNodes,
            provenDirectConsumers,
            provenTransitiveConsumers,
            orderedAffectedExternalFiles,
            orderedRewriteFiles,
            AddWarning);

        return new AssetImpactReport
        {
            SchemaVersion = AssetImpactReport.CurrentSchemaVersion,
            Operation = operation,
            Targets = orderedTargets,
            TargetNodes = targetNodes,
            ProvenDirectConsumers = provenDirectConsumers,
            ProvenTransitiveConsumers = provenTransitiveConsumers,
            HeuristicAssociations = heuristicAssociations,
            AffectedExternalFiles = orderedAffectedExternalFiles,
            DirectReferenceFilesRequiringRewrite = orderedRewriteFiles,
            AmbiguousOrBrokenWarnings = warnings,
            SelectiveExportClosure = selectiveExportClosure,
            OperationGuidance = guidance
        };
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

    private static List<AssetGraphNode> ResolveOrderedNodes(
        AssetDependencyGraph graph,
        HashSet<ScopedAssetKey> keys)
    {
        var nodes = new List<AssetGraphNode>(keys.Count);
        foreach (var key in keys)
        {
            if (graph.TryGetNode(key, out var node) && node != null)
            {
                nodes.Add(node);
            }
        }

        nodes.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        return nodes;
    }
}
