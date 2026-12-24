#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AssetStudio.Indexing.Graph;

public sealed class CompactDirectedGraphBuilder
{
    private CompactEdgeRecord[] _edges;
    private int _edgeCount;
    private int[]? _partitionIds;
    private int[] _ambigOffsets;
    private int[] _ambigNodes;
    private int _ambigGroupCount;
    private int _ambigNodeCount;

    public CompactDirectedGraphBuilder(int initialEdgeCapacity = 0, bool trackPartitions = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialEdgeCapacity);

        _edges = initialEdgeCapacity == 0 ? Array.Empty<CompactEdgeRecord>() : new CompactEdgeRecord[initialEdgeCapacity];
        if (trackPartitions)
        {
            _partitionIds = initialEdgeCapacity == 0 ? Array.Empty<int>() : new int[initialEdgeCapacity];
            if (initialEdgeCapacity > 0)
            {
                Array.Fill(_partitionIds, -1);
            }
        }

        _ambigOffsets = Array.Empty<int>();
        _ambigNodes = Array.Empty<int>();
    }

    public int EdgeCount => _edgeCount;

    public int AmbiguousGroupCount => _ambigGroupCount;

    public bool HasPartitions => _partitionIds is not null;

    public int AddEdge(in CompactEdgeRecord edge, int partitionId = -1)
    {
        if (edge.HasAmbiguousCandidates)
        {
            throw new ArgumentException(
                "Edges with HasAmbiguousCandidates must be added via AddAmbiguousEdge.",
                nameof(edge));
        }

        return AddEdgeCore(in edge, partitionId);
    }

    public int AddAmbiguousEdge(CompactEdgeRecord edge, ReadOnlySpan<int> candidateTargetNodes, int partitionId = -1)
    {
        if (edge.HasAuxData)
        {
            throw new ArgumentException(
                "An edge cannot set both HasAuxData and HasAmbiguousCandidates because both share AuxIndex.",
                nameof(edge));
        }

        int groupIndex = _ambigGroupCount;
        EnsureAmbigGroupCapacity(groupIndex + 2);
        if (groupIndex == 0)
        {
            _ambigOffsets[0] = 0;
        }

        if (!candidateTargetNodes.IsEmpty)
        {
            int[] scratch = ArrayPool<int>.Shared.Rent(candidateTargetNodes.Length);
            try
            {
                for (int i = 0; i < candidateTargetNodes.Length; i++)
                {
                    int candidate = candidateTargetNodes[i];
                    if (candidate < 0)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(candidateTargetNodes),
                            candidate,
                            "Ambiguous candidate node IDs must be non-negative.");
                    }

                    scratch[i] = candidate;
                }

                Array.Sort(scratch, 0, candidateTargetNodes.Length);

                int uniqueCount = 1;
                for (int i = 1; i < candidateTargetNodes.Length; i++)
                {
                    if (scratch[i] != scratch[uniqueCount - 1])
                    {
                        scratch[uniqueCount++] = scratch[i];
                    }
                }

                EnsureAmbigNodeCapacity(_ambigNodeCount + uniqueCount);
                Array.Copy(scratch, 0, _ambigNodes, _ambigNodeCount, uniqueCount);
                _ambigNodeCount += uniqueCount;
            }
            finally
            {
                ArrayPool<int>.Shared.Return(scratch, clearArray: false);
            }
        }

        _ambigGroupCount = groupIndex + 1;
        _ambigOffsets[_ambigGroupCount] = _ambigNodeCount;

        CompactEdgeRecord updated = edge.WithAuxAndFlags(
            groupIndex,
            edge.EdgeFlags | CompactEdgeFlags.HasAmbiguousCandidates);
        return AddEdgeCore(in updated, partitionId);
    }

    private int AddEdgeCore(in CompactEdgeRecord edge, int partitionId)
    {
        EnsureEdgeCapacity((long)_edgeCount + 1);

        int edgeId = _edgeCount++;
        _edges[edgeId] = edge;

        if (partitionId >= 0)
        {
            EnsurePartitionArray();
            _partitionIds![edgeId] = partitionId;
        }
        else if (_partitionIds is not null)
        {
            _partitionIds[edgeId] = -1;
        }

        return edgeId;
    }

    public CompactDirectedGraph Build(int nodeCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(nodeCount);

        int edgeCount = _edgeCount;
        int ambigGroupCount = _ambigGroupCount;
        int ambigNodeCount = _ambigNodeCount;

        CompactEdgeRecord[] edges = edgeCount == 0
            ? Array.Empty<CompactEdgeRecord>()
            : _edges.AsSpan(0, edgeCount).ToArray();

        int[]? partitionIds = _partitionIds is null
            ? null
            : edgeCount == 0
                ? Array.Empty<int>()
                : _partitionIds.AsSpan(0, edgeCount).ToArray();

        int[] ambigOffsets = ambigGroupCount == 0
            ? Array.Empty<int>()
            : _ambigOffsets.AsSpan(0, ambigGroupCount + 1).ToArray();

        int[] ambigNodes = ambigNodeCount == 0
            ? Array.Empty<int>()
            : _ambigNodes.AsSpan(0, ambigNodeCount).ToArray();

        for (int i = 0; i < ambigNodeCount; i++)
        {
            if ((uint)ambigNodes[i] >= (uint)nodeCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(nodeCount),
                    ambigNodes[i],
                    $"Ambiguous candidate node ID {ambigNodes[i]} exceeds node count {nodeCount}.");
            }
        }

        int[] forwardOffsets = new int[nodeCount + 1];
        int[] reverseOffsets = new int[nodeCount + 1];
        int[] ambigReverseOffsets = ambigNodeCount == 0 ? Array.Empty<int>() : new int[nodeCount + 1];
        int reverseEdgeCount = 0;
        int ambigReverseEdgeCount = 0;

        for (int edgeId = 0; edgeId < edgeCount; edgeId++)
        {
            ref readonly CompactEdgeRecord edge = ref edges[edgeId];
            if ((uint)edge.SourceNode >= (uint)nodeCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(nodeCount),
                    edge.SourceNode,
                    $"Edge {edgeId} source node {edge.SourceNode} is outside [0, {nodeCount}).");
            }

            if (edge.TargetNode < -1 || edge.TargetNode >= nodeCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(nodeCount),
                    edge.TargetNode,
                    $"Edge {edgeId} target node {edge.TargetNode} is outside [-1, {nodeCount}).");
            }

            forwardOffsets[edge.SourceNode + 1]++;
            if (edge.TargetNode >= 0)
            {
                reverseOffsets[edge.TargetNode + 1]++;
                reverseEdgeCount++;
            }

            if (edge.HasAuxData && edge.HasAmbiguousCandidates)
            {
                throw new InvalidOperationException(
                    $"Edge {edgeId} cannot set both HasAuxData and HasAmbiguousCandidates.");
            }

            if (edge.HasAmbiguousCandidates)
            {
                if ((uint)edge.AuxIndex >= (uint)ambigGroupCount)
                {
                    throw new InvalidOperationException(
                        $"Edge {edgeId} ambiguous group index {edge.AuxIndex} is outside [0, {ambigGroupCount}).");
                }

                if (ambigNodeCount > 0)
                {
                    int start = ambigOffsets[edge.AuxIndex];
                    int end = ambigOffsets[edge.AuxIndex + 1];
                    for (int i = start; i < end; i++)
                    {
                        ambigReverseOffsets[ambigNodes[i] + 1]++;
                        ambigReverseEdgeCount++;
                    }
                }
            }
        }

        for (int node = 0; node < nodeCount; node++)
        {
            forwardOffsets[node + 1] += forwardOffsets[node];
            reverseOffsets[node + 1] += reverseOffsets[node];
            if (ambigReverseOffsets.Length > 0)
            {
                ambigReverseOffsets[node + 1] += ambigReverseOffsets[node];
            }
        }

        int[] forwardEdgeIds = edgeCount == 0 ? Array.Empty<int>() : new int[edgeCount];
        int[] reverseEdgeIds = reverseEdgeCount == 0 ? Array.Empty<int>() : new int[reverseEdgeCount];
        int[] ambigReverseEdgeIds = ambigReverseEdgeCount == 0 ? Array.Empty<int>() : new int[ambigReverseEdgeCount];

        int[] forwardCursor = ArrayPool<int>.Shared.Rent(nodeCount);
        int[] reverseCursor = ArrayPool<int>.Shared.Rent(nodeCount);
        int[]? ambigReverseCursor = ambigReverseEdgeCount > 0 ? ArrayPool<int>.Shared.Rent(nodeCount) : null;
        try
        {
            if (nodeCount > 0)
            {
                Array.Copy(forwardOffsets, 0, forwardCursor, 0, nodeCount);
                Array.Copy(reverseOffsets, 0, reverseCursor, 0, nodeCount);
                if (ambigReverseCursor is not null)
                {
                    Array.Copy(ambigReverseOffsets, 0, ambigReverseCursor, 0, nodeCount);
                }
            }

            for (int edgeId = 0; edgeId < edgeCount; edgeId++)
            {
                ref readonly CompactEdgeRecord edge = ref edges[edgeId];
                forwardEdgeIds[forwardCursor[edge.SourceNode]++] = edgeId;
                if (edge.TargetNode >= 0)
                {
                    reverseEdgeIds[reverseCursor[edge.TargetNode]++] = edgeId;
                }

                if (ambigReverseCursor is not null && edge.HasAmbiguousCandidates)
                {
                    int start = ambigOffsets[edge.AuxIndex];
                    int end = ambigOffsets[edge.AuxIndex + 1];
                    for (int i = start; i < end; i++)
                    {
                        ambigReverseEdgeIds[ambigReverseCursor[ambigNodes[i]]++] = edgeId;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(forwardCursor, clearArray: false);
            ArrayPool<int>.Shared.Return(reverseCursor, clearArray: false);
            if (ambigReverseCursor is not null)
            {
                ArrayPool<int>.Shared.Return(ambigReverseCursor, clearArray: false);
            }
        }

        return CompactDirectedGraph.CreateFromValidatedArrays(
            nodeCount,
            edges,
            forwardOffsets,
            forwardEdgeIds,
            reverseOffsets,
            reverseEdgeIds,
            ambigOffsets,
            ambigNodes,
            ambigReverseOffsets,
            ambigReverseEdgeIds,
            partitionIds);
    }

    private void EnsureEdgeCapacity(long required)
    {
        if (required > Array.MaxLength)
        {
            throw new InvalidOperationException($"Edge count cannot exceed {Array.MaxLength}.");
        }

        if (required <= _edges.Length)
        {
            return;
        }

        int newCapacity = GrowCapacity(_edges.Length, (int)required, 16);
        Array.Resize(ref _edges, newCapacity);
        if (_partitionIds is not null)
        {
            int oldLength = _partitionIds.Length;
            Array.Resize(ref _partitionIds, newCapacity);
            Array.Fill(_partitionIds, -1, oldLength, newCapacity - oldLength);
        }
    }

    private void EnsurePartitionArray()
    {
        if (_partitionIds is not null)
        {
            return;
        }

        int[] partitions = new int[_edges.Length];
        Array.Fill(partitions, -1);
        _partitionIds = partitions;
    }

    private void EnsureAmbigGroupCapacity(int required)
    {
        if (required <= _ambigOffsets.Length)
        {
            return;
        }

        int newCapacity = GrowCapacity(_ambigOffsets.Length, required, 16);
        Array.Resize(ref _ambigOffsets, newCapacity);
    }

    private void EnsureAmbigNodeCapacity(int required)
    {
        if (required <= _ambigNodes.Length)
        {
            return;
        }

        int newCapacity = GrowCapacity(_ambigNodes.Length, required, 32);
        Array.Resize(ref _ambigNodes, newCapacity);
    }

    private static int GrowCapacity(int current, int required, int minimum)
    {
        long doubled = (long)current * 2;
        if (doubled < minimum)
        {
            doubled = minimum;
        }

        long target = doubled > required ? doubled : required;
        if (target > Array.MaxLength)
        {
            target = Array.MaxLength;
        }

        return (int)target;
    }
}

public sealed class CompactDirectedGraph
{
    private readonly int _nodeCount;
    private readonly CompactEdgeRecord[] _edges;
    private readonly int[] _forwardOffsets;
    private readonly int[] _forwardEdgeIds;
    private readonly int[] _reverseOffsets;
    private readonly int[] _reverseEdgeIds;
    private readonly int[] _ambigOffsets;
    private readonly int[] _ambigNodes;
    private readonly int[] _ambigReverseOffsets;
    private readonly int[] _ambigReverseEdgeIds;
    private readonly int[]? _partitionIds;

    private CompactDirectedGraph(
        int nodeCount,
        CompactEdgeRecord[] edges,
        int[] forwardOffsets,
        int[] forwardEdgeIds,
        int[] reverseOffsets,
        int[] reverseEdgeIds,
        int[] ambigOffsets,
        int[] ambigNodes,
        int[] ambigReverseOffsets,
        int[] ambigReverseEdgeIds,
        int[]? partitionIds)
    {
        _nodeCount = nodeCount;
        _edges = edges;
        _forwardOffsets = forwardOffsets;
        _forwardEdgeIds = forwardEdgeIds;
        _reverseOffsets = reverseOffsets;
        _reverseEdgeIds = reverseEdgeIds;
        _ambigOffsets = ambigOffsets;
        _ambigNodes = ambigNodes;
        _ambigReverseOffsets = ambigReverseOffsets;
        _ambigReverseEdgeIds = ambigReverseEdgeIds;
        _partitionIds = partitionIds;
    }

    public static CompactDirectedGraph Empty { get; } = CreateFromValidatedArrays(
        0,
        Array.Empty<CompactEdgeRecord>(),
        new int[1],
        Array.Empty<int>(),
        new int[1],
        Array.Empty<int>(),
        Array.Empty<int>(),
        Array.Empty<int>(),
        Array.Empty<int>(),
        Array.Empty<int>(),
        partitionIds: null);

    public int NodeCount => _nodeCount;

    public int EdgeCount => _edges.Length;

    public int AmbiguousGroupCount => _ambigOffsets.Length == 0 ? 0 : _ambigOffsets.Length - 1;

    public int AmbiguousNodeCount => _ambigNodes.Length;

    public bool HasPartitions => _partitionIds is not null;

    public ReadOnlySpan<CompactEdgeRecord> Edges => _edges;

    public long EstimatedMemoryBytes =>
        ((long)_edges.Length * Unsafe.SizeOf<CompactEdgeRecord>()) +
        (((long)_forwardOffsets.Length +
          _forwardEdgeIds.Length +
          _reverseOffsets.Length +
          _reverseEdgeIds.Length +
          _ambigOffsets.Length +
          _ambigNodes.Length +
          _ambigReverseOffsets.Length +
          _ambigReverseEdgeIds.Length +
          (_partitionIds?.Length ?? 0)) * sizeof(int));

    internal CompactEdgeRecord[] RawEdges => _edges;

    internal int[] RawForwardOffsets => _forwardOffsets;

    internal int[] RawForwardEdgeIds => _forwardEdgeIds;

    internal int[] RawReverseOffsets => _reverseOffsets;

    internal int[] RawReverseEdgeIds => _reverseEdgeIds;

    internal int[] RawAmbigOffsets => _ambigOffsets;

    internal int[] RawAmbigNodes => _ambigNodes;

    internal int[] RawAmbigReverseOffsets => _ambigReverseOffsets;

    internal int[] RawAmbigReverseEdgeIds => _ambigReverseEdgeIds;

    internal int[]? RawPartitionIds => _partitionIds;

    public ref readonly CompactEdgeRecord GetEdge(int edgeId)
    {
        if ((uint)edgeId >= (uint)_edges.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(edgeId), edgeId, "Edge ID is outside the graph bounds.");
        }

        return ref _edges[edgeId];
    }

    public ReadOnlySpan<int> GetOutgoingEdgeIds(int nodeId)
    {
        if ((uint)nodeId >= (uint)_nodeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "Node ID is outside the graph bounds.");
        }

        int start = _forwardOffsets[nodeId];
        int length = _forwardOffsets[nodeId + 1] - start;
        return _forwardEdgeIds.AsSpan(start, length);
    }

    public ReadOnlySpan<int> GetIncomingEdgeIds(int nodeId)
    {
        if ((uint)nodeId >= (uint)_nodeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "Node ID is outside the graph bounds.");
        }

        int start = _reverseOffsets[nodeId];
        int length = _reverseOffsets[nodeId + 1] - start;
        return _reverseEdgeIds.AsSpan(start, length);
    }

    public ReadOnlySpan<int> GetAmbiguousCandidateNodes(int ambiguousGroupIndex)
    {
        if ((uint)ambiguousGroupIndex >= (uint)AmbiguousGroupCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ambiguousGroupIndex),
                ambiguousGroupIndex,
                "Ambiguous group index is outside the graph bounds.");
        }

        int start = _ambigOffsets[ambiguousGroupIndex];
        int length = _ambigOffsets[ambiguousGroupIndex + 1] - start;
        return _ambigNodes.AsSpan(start, length);
    }

    public ReadOnlySpan<int> GetAmbiguousIncomingEdgeIds(int candidateNodeId)
    {
        if ((uint)candidateNodeId >= (uint)_nodeCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(candidateNodeId),
                candidateNodeId,
                "Node ID is outside the graph bounds.");
        }

        if (_ambigReverseOffsets.Length == 0)
        {
            return ReadOnlySpan<int>.Empty;
        }

        int start = _ambigReverseOffsets[candidateNodeId];
        int length = _ambigReverseOffsets[candidateNodeId + 1] - start;
        return _ambigReverseEdgeIds.AsSpan(start, length);
    }

    public int GetEdgePartition(int edgeId)
    {
        if ((uint)edgeId >= (uint)_edges.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(edgeId), edgeId, "Edge ID is outside the graph bounds.");
        }

        return _partitionIds is null ? -1 : _partitionIds[edgeId];
    }

    public void CountEdgesByClassification(
        out int proven,
        out int heuristic,
        out int ambiguous,
        out int missing,
        out int incompatible,
        out int circular)
    {
        proven = 0;
        heuristic = 0;
        ambiguous = 0;
        missing = 0;
        incompatible = 0;
        circular = 0;

        CompactEdgeRecord[] edges = _edges;
        for (int i = 0; i < edges.Length; i++)
        {
            ref readonly CompactEdgeRecord edge = ref edges[i];
            switch (edge.ResolutionStatus)
            {
                case CompactResolutionStatus.Resolved:
                    if (edge.IsHeuristic)
                    {
                        heuristic++;
                    }
                    else
                    {
                        proven++;
                    }
                    break;
                case CompactResolutionStatus.Missing:
                    missing++;
                    break;
                case CompactResolutionStatus.Ambiguous:
                    ambiguous++;
                    break;
                case CompactResolutionStatus.Incompatible:
                    incompatible++;
                    break;
                case CompactResolutionStatus.Circular:
                    circular++;
                    break;
            }
        }
    }

    public CompactDirectedGraph CreateFilteredCopy(in CompactEdgeFilter filter, bool preservePartitions = true)
    {
        CompactDirectedGraphBuilder builder = new(
            initialEdgeCapacity: 0,
            trackPartitions: preservePartitions && _partitionIds is not null);

        for (int edgeId = 0; edgeId < _edges.Length; edgeId++)
        {
            ref readonly CompactEdgeRecord edge = ref _edges[edgeId];
            if (!edge.Matches(in filter))
            {
                continue;
            }

            int partition = preservePartitions && _partitionIds is not null ? _partitionIds[edgeId] : -1;
            if (edge.HasAmbiguousCandidates)
            {
                builder.AddAmbiguousEdge(edge, GetAmbiguousCandidateNodes(edge.AuxIndex), partition);
            }
            else
            {
                builder.AddEdge(in edge, partition);
            }
        }

        return builder.Build(_nodeCount);
    }

    public CompactDirectedGraph WithUpdatedEdgeStatuses(
        ReadOnlySpan<KeyValuePair<int, CompactResolutionStatus>> updates)
    {
        if (updates.IsEmpty)
        {
            return this;
        }

        CompactEdgeRecord[] clonedEdges = new CompactEdgeRecord[_edges.Length];
        Array.Copy(_edges, clonedEdges, _edges.Length);

        for (int i = 0; i < updates.Length; i++)
        {
            int edgeId = updates[i].Key;
            if ((uint)edgeId >= (uint)clonedEdges.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(updates), edgeId, "Edge ID is outside the graph bounds.");
            }

            clonedEdges[edgeId] = clonedEdges[edgeId].WithStatus(updates[i].Value);
        }

        return CreateFromValidatedArrays(
            _nodeCount,
            clonedEdges,
            _forwardOffsets,
            _forwardEdgeIds,
            _reverseOffsets,
            _reverseEdgeIds,
            _ambigOffsets,
            _ambigNodes,
            _ambigReverseOffsets,
            _ambigReverseEdgeIds,
            _partitionIds);
    }

    public CompactDirectedGraph BuildWithPartitionReplacement(
        int newNodeCount,
        ReadOnlySpan<int> replacedPartitionIds,
        ReadOnlySpan<CompactEdgeRecord> replacementEdges,
        ReadOnlySpan<int> replacementEdgePartitions,
        IReadOnlyList<int[]>? replacementAmbiguousCandidates = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(newNodeCount);
        if (replacementEdges.Length != replacementEdgePartitions.Length)
        {
            throw new ArgumentException("Replacement edges and partition ID arrays must have identical lengths.");
        }

        if (!replacedPartitionIds.IsEmpty && _partitionIds is null)
        {
            throw new InvalidOperationException("Cannot replace partitions on a graph built without partition IDs.");
        }

        HashSet<int>? replacedSet = null;
        if (replacedPartitionIds.Length > 8)
        {
            replacedSet = new HashSet<int>(replacedPartitionIds.Length);
            for (int i = 0; i < replacedPartitionIds.Length; i++)
            {
                replacedSet.Add(replacedPartitionIds[i]);
            }
        }

        long combinedEdgeCount = (long)_edges.Length + replacementEdges.Length;
        int initialEdgeCapacity = combinedEdgeCount > Array.MaxLength ? Array.MaxLength : (int)combinedEdgeCount;
        CompactDirectedGraphBuilder builder = new(
            initialEdgeCapacity: initialEdgeCapacity,
            trackPartitions: _partitionIds is not null || replacementEdgePartitions.Length > 0);

        for (int edgeId = 0; edgeId < _edges.Length; edgeId++)
        {
            int partition = _partitionIds is null ? -1 : _partitionIds[edgeId];
            if (IsPartitionReplaced(partition, replacedPartitionIds, replacedSet))
            {
                continue;
            }

            ref readonly CompactEdgeRecord edge = ref _edges[edgeId];
            if (edge.HasAmbiguousCandidates)
            {
                builder.AddAmbiguousEdge(edge, GetAmbiguousCandidateNodes(edge.AuxIndex), partition);
            }
            else
            {
                builder.AddEdge(in edge, partition);
            }
        }

        for (int i = 0; i < replacementEdges.Length; i++)
        {
            ref readonly CompactEdgeRecord edge = ref replacementEdges[i];
            int partition = replacementEdgePartitions[i];
            if (edge.HasAmbiguousCandidates)
            {
                if (replacementAmbiguousCandidates is null)
                {
                    throw new ArgumentException(
                        "Replacement ambiguous candidates must be supplied when replacement edges carry ambiguous candidates.",
                        nameof(replacementAmbiguousCandidates));
                }

                if ((uint)edge.AuxIndex >= (uint)replacementAmbiguousCandidates.Count)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(replacementAmbiguousCandidates),
                        edge.AuxIndex,
                        "Replacement edge ambiguous group index is out of range.");
                }

                int[]? candidates = replacementAmbiguousCandidates[edge.AuxIndex];
                if (candidates is null)
                {
                    throw new ArgumentException(
                        $"Replacement ambiguous candidate list at index {edge.AuxIndex} is null.",
                        nameof(replacementAmbiguousCandidates));
                }

                builder.AddAmbiguousEdge(edge, candidates, partition);
            }
            else
            {
                builder.AddEdge(in edge, partition);
            }
        }

        return builder.Build(newNodeCount);
    }

    internal static CompactDirectedGraph CreateFromValidatedArrays(
        int nodeCount,
        CompactEdgeRecord[] edges,
        int[] forwardOffsets,
        int[] forwardEdgeIds,
        int[] reverseOffsets,
        int[] reverseEdgeIds,
        int[] ambigOffsets,
        int[] ambigNodes,
        int[] ambigReverseOffsets,
        int[] ambigReverseEdgeIds,
        int[]? partitionIds) => new(
        nodeCount,
        edges,
        forwardOffsets,
        forwardEdgeIds,
        reverseOffsets,
        reverseEdgeIds,
        ambigOffsets,
        ambigNodes,
        ambigReverseOffsets,
        ambigReverseEdgeIds,
        partitionIds);

    private static bool IsPartitionReplaced(
        int partition,
        ReadOnlySpan<int> replacedPartitionIds,
        HashSet<int>? replacedSet)
    {
        if (replacedSet is not null)
        {
            return replacedSet.Contains(partition);
        }

        for (int i = 0; i < replacedPartitionIds.Length; i++)
        {
            if (replacedPartitionIds[i] == partition)
            {
                return true;
            }
        }

        return false;
    }
}
