#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Indexing.Graph;

public readonly record struct GraphPageRequest
{
    private readonly int _offset;
    private readonly int _limit;

    public GraphPageRequest(int offset, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        _offset = offset;
        _limit = limit;
    }

    public int Offset
    {
        get => _offset;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _offset = value;
        }
    }

    public int Limit
    {
        get => _limit;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _limit = value;
        }
    }
}

public sealed record GraphPageResult<T>(IReadOnlyList<T> Items, int Offset, int Limit, int TotalCount)
{
    public bool HasPrevious => Offset > 0;

    public bool HasNext => (long)Offset + Items.Count < TotalCount;
}

public enum GraphTraversalDirection : byte
{
    Outgoing = 0,
    Incoming = 1
}

public sealed class CompactSccResult
{
    private readonly int[] _nodeToComponent;
    private readonly int[] _componentOffsets;
    private readonly int[] _componentNodes;
    private readonly CompactBitSet _cyclicComponents;

    internal CompactSccResult(
        int[] nodeToComponent,
        int[] componentOffsets,
        int[] componentNodes,
        CompactBitSet cyclicComponents)
    {
        _nodeToComponent = nodeToComponent;
        _componentOffsets = componentOffsets;
        _componentNodes = componentNodes;
        _cyclicComponents = cyclicComponents;
    }

    public int NodeCount => _nodeToComponent.Length;

    public int ComponentCount => _componentOffsets.Length == 0 ? 0 : _componentOffsets.Length - 1;

    public int CyclicComponentCount => _cyclicComponents.Count;

    public ReadOnlySpan<int> NodeToComponent => _nodeToComponent;

    public ReadOnlySpan<int> GetComponentNodes(int componentId)
    {
        if ((uint)componentId >= (uint)ComponentCount)
        {
            throw new ArgumentOutOfRangeException(nameof(componentId), componentId, "Component ID is outside bounds.");
        }

        int start = _componentOffsets[componentId];
        int length = _componentOffsets[componentId + 1] - start;
        return _componentNodes.AsSpan(start, length);
    }

    public int GetComponentSize(int componentId)
    {
        if ((uint)componentId >= (uint)ComponentCount)
        {
            throw new ArgumentOutOfRangeException(nameof(componentId), componentId, "Component ID is outside bounds.");
        }

        return _componentOffsets[componentId + 1] - _componentOffsets[componentId];
    }

    public bool IsComponentCyclic(int componentId)
    {
        if ((uint)componentId >= (uint)ComponentCount)
        {
            throw new ArgumentOutOfRangeException(nameof(componentId), componentId, "Component ID is outside bounds.");
        }

        return _cyclicComponents.Contains(componentId);
    }

    public bool IsNodeInCycle(int nodeId)
    {
        if ((uint)nodeId >= (uint)_nodeToComponent.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "Node ID is outside bounds.");
        }

        return _cyclicComponents.Contains(_nodeToComponent[nodeId]);
    }

    public int[] CollectCycleEdgeIds(
        CompactDirectedGraph graph,
        in CompactEdgeFilter filter,
        bool ignoreStructuralBackLinks = true,
        CancellationToken cancellationToken = default)
    {
        List<int> edgeIds = new();
        CollectCycleEdgeIds(graph, in filter, edgeIds, ignoreStructuralBackLinks, cancellationToken);
        return edgeIds.Count == 0 ? Array.Empty<int>() : edgeIds.ToArray();
    }

    public void CollectCycleEdgeIds(
        CompactDirectedGraph graph,
        in CompactEdgeFilter filter,
        List<int> destination,
        bool ignoreStructuralBackLinks = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(destination);
        if (graph.NodeCount != _nodeToComponent.Length)
        {
            throw new ArgumentException("Graph node count does not match SCC result node count.", nameof(graph));
        }

        if (_cyclicComponents.IsEmpty)
        {
            return;
        }

        ReadOnlySpan<CompactEdgeRecord> edges = graph.Edges;
        for (int edgeId = 0; edgeId < edges.Length; edgeId++)
        {
            if ((edgeId & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            ref readonly CompactEdgeRecord edge = ref edges[edgeId];
            if (!edge.Matches(in filter) || (ignoreStructuralBackLinks && edge.IsStructuralBackLink))
            {
                continue;
            }

            int sourceComp = _nodeToComponent[edge.SourceNode];
            if (!_cyclicComponents.Contains(sourceComp))
            {
                continue;
            }

            bool isCycleEdge = false;
            if (edge.TargetNode >= 0 && _nodeToComponent[edge.TargetNode] == sourceComp)
            {
                isCycleEdge = true;
            }
            else if (filter.IncludeAmbiguous && edge.HasAmbiguousCandidates)
            {
                ReadOnlySpan<int> candidates = graph.GetAmbiguousCandidateNodes(edge.AuxIndex);
                for (int i = 0; i < candidates.Length; i++)
                {
                    if (_nodeToComponent[candidates[i]] == sourceComp)
                    {
                        isCycleEdge = true;
                        break;
                    }
                }
            }

            if (isCycleEdge)
            {
                destination.Add(edgeId);
            }
        }
    }
}

public static class CompactGraphAlgorithms
{
    private readonly struct PathEntry
    {
        public readonly int NodeId;
        public readonly int EdgeId;
        public readonly int ParentIndex;
        public readonly int Depth;

        public PathEntry(int nodeId, int edgeId, int parentIndex, int depth)
        {
            NodeId = nodeId;
            EdgeId = edgeId;
            ParentIndex = parentIndex;
            Depth = depth;
        }
    }

    private struct TarjanFrame
    {
        public readonly int Node;
        public int EdgeCursor;
        public int AmbigCursor;

        public TarjanFrame(int node)
        {
            Node = node;
            EdgeCursor = 0;
            AmbigCursor = -1;
        }
    }

    public static CompactBitSet CollectTransitiveReachableBitSet(
        CompactDirectedGraph graph,
        ReadOnlySpan<int> startNodes,
        GraphTraversalDirection direction,
        in CompactEdgeFilter filter,
        int maxDepth = int.MaxValue,
        bool includeStartNodes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ValidateTraversalInputs(graph, startNodes, maxDepth, cancellationToken);

        CompactBitSet visited = new(graph.NodeCount);
        RunBfsPersistent(
            graph,
            startNodes,
            direction,
            in filter,
            visited,
            parentEdgeIds: null,
            parentNodeIds: null,
            distances: null,
            maxDepth,
            cancellationToken);

        if (!includeStartNodes)
        {
            for (int i = 0; i < startNodes.Length; i++)
            {
                visited.Remove(startNodes[i]);
            }
        }

        return visited;
    }

    public static int[] CollectTransitiveReachable(
        CompactDirectedGraph graph,
        ReadOnlySpan<int> startNodes,
        GraphTraversalDirection direction,
        in CompactEdgeFilter filter,
        int maxDepth = int.MaxValue,
        bool includeStartNodes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ValidateTraversalInputs(graph, startNodes, maxDepth, cancellationToken);

        PooledBitSet visited = new(graph.NodeCount);
        try
        {
            RunBfsPooled(
                graph,
                startNodes,
                direction,
                in filter,
                ref visited,
                maxDepth,
                cancellationToken);

            if (!includeStartNodes)
            {
                for (int i = 0; i < startNodes.Length; i++)
                {
                    visited.Remove(startNodes[i]);
                }
            }

            int count = visited.Count();
            if (count == 0)
            {
                return Array.Empty<int>();
            }

            List<int> buffer = new(count);
            visited.CopySetBitsTo(buffer);
            return buffer.ToArray();
        }
        finally
        {
            visited.Dispose();
        }
    }

    public static GraphPageResult<int> GetTransitivePage(
        CompactDirectedGraph graph,
        ReadOnlySpan<int> startNodes,
        GraphTraversalDirection direction,
        in CompactEdgeFilter filter,
        GraphPageRequest page,
        int maxDepth = int.MaxValue,
        bool includeStartNodes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ValidateTraversalInputs(graph, startNodes, maxDepth, cancellationToken);

        PooledBitSet visited = new(graph.NodeCount);
        try
        {
            RunBfsPooled(
                graph,
                startNodes,
                direction,
                in filter,
                ref visited,
                maxDepth,
                cancellationToken);

            if (!includeStartNodes)
            {
                for (int i = 0; i < startNodes.Length; i++)
                {
                    visited.Remove(startNodes[i]);
                }
            }

            List<int> items = page.Limit > 0 ? new List<int>() : new List<int>(0);
            visited.CopyPageTo(page.Offset, page.Limit, items, out int totalCount);
            return new GraphPageResult<int>(
                items.Count == 0 ? Array.Empty<int>() : items,
                page.Offset,
                page.Limit,
                totalCount);
        }
        finally
        {
            visited.Dispose();
        }
    }

    public static CompactBitSet FindShortestPathsToAll(
        CompactDirectedGraph graph,
        ReadOnlySpan<int> startNodes,
        GraphTraversalDirection direction,
        in CompactEdgeFilter filter,
        int[]? parentEdgeIds = null,
        int[]? parentNodeIds = null,
        int[]? distances = null,
        int maxDepth = int.MaxValue,
        bool includeStartNodes = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ValidateTraversalInputs(graph, startNodes, maxDepth, cancellationToken);

        if (parentEdgeIds is not null)
        {
            if (parentEdgeIds.Length < graph.NodeCount)
            {
                throw new ArgumentException("Parent edge array length must be at least Graph.NodeCount.", nameof(parentEdgeIds));
            }

            Array.Fill(parentEdgeIds, -1, 0, graph.NodeCount);
        }

        if (parentNodeIds is not null)
        {
            if (parentNodeIds.Length < graph.NodeCount)
            {
                throw new ArgumentException("Parent node array length must be at least Graph.NodeCount.", nameof(parentNodeIds));
            }

            Array.Fill(parentNodeIds, -1, 0, graph.NodeCount);
        }

        if (distances is not null)
        {
            if (distances.Length < graph.NodeCount)
            {
                throw new ArgumentException("Distances array length must be at least Graph.NodeCount.", nameof(distances));
            }

            Array.Fill(distances, -1, 0, graph.NodeCount);
        }

        CompactBitSet visited = new(graph.NodeCount);
        RunBfsPersistent(
            graph,
            startNodes,
            direction,
            in filter,
            visited,
            parentEdgeIds,
            parentNodeIds,
            distances,
            maxDepth,
            cancellationToken);

        if (!includeStartNodes)
        {
            for (int i = 0; i < startNodes.Length; i++)
            {
                visited.Remove(startNodes[i]);
            }
        }

        return visited;
    }

    public static void ReconstructEdgePath(
        CompactDirectedGraph graph,
        int targetNode,
        ReadOnlySpan<int> parentEdgeIds,
        GraphTraversalDirection direction,
        List<int> destination)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(destination);
        if ((uint)targetNode >= (uint)graph.NodeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(targetNode), targetNode, "Target node is outside graph bounds.");
        }

        if (parentEdgeIds.Length < graph.NodeCount)
        {
            throw new ArgumentException("Parent edge array length must be at least Graph.NodeCount.", nameof(parentEdgeIds));
        }

        int startLength = destination.Count;
        int current = targetNode;
        int steps = 0;
        while (true)
        {
            int edgeId = parentEdgeIds[current];
            if (edgeId < 0)
            {
                break;
            }

            if (++steps > graph.NodeCount)
            {
                destination.RemoveRange(startLength, destination.Count - startLength);
                throw new InvalidOperationException("Cycle detected while reconstructing edge path.");
            }

            ref readonly CompactEdgeRecord edge = ref graph.GetEdge(edgeId);
            if (direction == GraphTraversalDirection.Incoming && edge.HasAmbiguousCandidates)
            {
                destination.RemoveRange(startLength, destination.Count - startLength);
                throw new InvalidOperationException(
                    "Cannot reconstruct an incoming path across an ambiguous edge without parentNodeIds.");
            }

            destination.Add(edgeId);
            current = direction == GraphTraversalDirection.Outgoing ? edge.SourceNode : edge.TargetNode;
            if (current < 0)
            {
                break;
            }
        }

        int addedCount = destination.Count - startLength;
        if (addedCount > 1)
        {
            destination.Reverse(startLength, addedCount);
        }
    }

    public static void ReconstructEdgePath(
        CompactDirectedGraph graph,
        int targetNode,
        ReadOnlySpan<int> parentEdgeIds,
        ReadOnlySpan<int> parentNodeIds,
        List<int> destination)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(destination);
        if ((uint)targetNode >= (uint)graph.NodeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(targetNode), targetNode, "Target node is outside graph bounds.");
        }

        if (parentEdgeIds.Length < graph.NodeCount)
        {
            throw new ArgumentException("Parent edge array length must be at least Graph.NodeCount.", nameof(parentEdgeIds));
        }

        if (parentNodeIds.Length < graph.NodeCount)
        {
            throw new ArgumentException("Parent node array length must be at least Graph.NodeCount.", nameof(parentNodeIds));
        }

        int startLength = destination.Count;
        int current = targetNode;
        int steps = 0;
        while (true)
        {
            int edgeId = parentEdgeIds[current];
            if (edgeId < 0)
            {
                break;
            }

            if (++steps > graph.NodeCount)
            {
                destination.RemoveRange(startLength, destination.Count - startLength);
                throw new InvalidOperationException("Cycle detected while reconstructing edge path.");
            }

            int parentNode = parentNodeIds[current];
            if (parentNode < 0)
            {
                break;
            }

            if (parentNode >= graph.NodeCount)
            {
                destination.RemoveRange(startLength, destination.Count - startLength);
                throw new InvalidOperationException($"Parent node ID {parentNode} is outside graph bounds.");
            }

            destination.Add(edgeId);
            current = parentNode;
        }

        int addedCount = destination.Count - startLength;
        if (addedCount > 1)
        {
            destination.Reverse(startLength, addedCount);
        }
    }

    public static IReadOnlyList<int[]> FindSimplePaths(
        CompactDirectedGraph graph,
        int fromNode,
        int toNode,
        in CompactEdgeFilter filter,
        int maxDepth = int.MaxValue,
        int maxPaths = int.MaxValue,
        int? maxExpansions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();

        if ((uint)fromNode >= (uint)graph.NodeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(fromNode), fromNode, "Source node is outside graph bounds.");
        }

        if ((uint)toNode >= (uint)graph.NodeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(toNode), toNode, "Target node is outside graph bounds.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(maxDepth);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPaths);
        if (maxExpansions.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maxExpansions.Value);
        }

        if (maxPaths == 0)
        {
            return Array.Empty<int[]>();
        }

        if (fromNode == toNode)
        {
            return [Array.Empty<int>()];
        }

        if (maxDepth == 0)
        {
            return Array.Empty<int[]>();
        }

        List<int[]> results = new();
        PathEntry[] entries = ArrayPool<PathEntry>.Shared.Rent(64);
        int head = 0;
        int tail = 0;
        int expansions = 0;

        try
        {
            entries[tail++] = new PathEntry(fromNode, -1, -1, 0);

            while (head < tail && results.Count < maxPaths)
            {
                if ((head & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (maxExpansions.HasValue && expansions >= maxExpansions.Value)
                {
                    break;
                }

                int currentIndex = head++;
                expansions++;
                PathEntry current = entries[currentIndex];
                if (current.Depth >= maxDepth)
                {
                    continue;
                }

                ReadOnlySpan<int> outgoing = graph.GetOutgoingEdgeIds(current.NodeId);
                for (int i = 0; i < outgoing.Length && results.Count < maxPaths; i++)
                {
                    int edgeId = outgoing[i];
                    ref readonly CompactEdgeRecord edge = ref graph.GetEdge(edgeId);
                    if (!edge.Matches(in filter))
                    {
                        continue;
                    }

                    if (edge.TargetNode >= 0)
                    {
                        ProcessSimplePathCandidate(
                            edge.TargetNode,
                            edgeId,
                            currentIndex,
                            current.Depth + 1,
                            toNode,
                            ref entries,
                            ref tail,
                            results);
                    }

                    if (filter.IncludeAmbiguous && edge.HasAmbiguousCandidates && results.Count < maxPaths)
                    {
                        ReadOnlySpan<int> candidates = graph.GetAmbiguousCandidateNodes(edge.AuxIndex);
                        for (int j = 0; j < candidates.Length && results.Count < maxPaths; j++)
                        {
                            int candidate = candidates[j];
                            if (candidate == edge.TargetNode)
                            {
                                continue;
                            }

                            ProcessSimplePathCandidate(
                                candidate,
                                edgeId,
                                currentIndex,
                                current.Depth + 1,
                                toNode,
                                ref entries,
                                ref tail,
                                results);
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<PathEntry>.Shared.Return(entries, clearArray: false);
        }

        return results;
    }

    public static CompactSccResult ComputeStronglyConnectedComponents(
        CompactDirectedGraph graph,
        in CompactEdgeFilter filter,
        bool ignoreStructuralBackLinks = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();

        int nodeCount = graph.NodeCount;
        if (nodeCount == 0)
        {
            return new CompactSccResult(
                Array.Empty<int>(),
                Array.Empty<int>(),
                Array.Empty<int>(),
                new CompactBitSet(0));
        }

        int[] nodeToComponent = new int[nodeCount];
        CompactBitSet cyclicComponents = new();

        int[]? disc = null;
        int[]? low = null;
        int[]? tarjanStack = null;
        TarjanFrame[]? callStack = null;
        PooledBitSet onStack = default;
        PooledBitSet selfLoops = default;

        int componentCount = 0;
        int nextIndex = 0;
        int tarjanTop = 0;
        int callTop = 0;
        int stepCounter = 0;

        try
        {
            disc = ArrayPool<int>.Shared.Rent(nodeCount);
            low = ArrayPool<int>.Shared.Rent(nodeCount);
            tarjanStack = ArrayPool<int>.Shared.Rent(nodeCount);
            callStack = ArrayPool<TarjanFrame>.Shared.Rent(Math.Min(nodeCount, 256));
            onStack = new PooledBitSet(nodeCount);
            selfLoops = new PooledBitSet(nodeCount);
            Array.Fill(disc, -1, 0, nodeCount);

            for (int start = 0; start < nodeCount; start++)
            {
                if (disc[start] != -1)
                {
                    continue;
                }

                disc[start] = nextIndex;
                low[start] = nextIndex;
                nextIndex++;
                tarjanStack[tarjanTop++] = start;
                onStack.TryAdd(start);
                if (callTop == callStack.Length)
                {
                    callStack = GrowTarjanStack(callStack);
                }

                callStack[callTop++] = new TarjanFrame(start);

                while (callTop > 0)
                {
                    if ((++stepCounter & 0x3FF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    ref TarjanFrame frame = ref callStack[callTop - 1];
                    int node = frame.Node;
                    ReadOnlySpan<int> outgoing = graph.GetOutgoingEdgeIds(node);

                    int neighbor = -1;
                    bool hasNeighbor = false;

                    while (!hasNeighbor)
                    {
                        if (frame.AmbigCursor >= 0)
                        {
                            ref readonly CompactEdgeRecord ambigEdge = ref graph.GetEdge(outgoing[frame.EdgeCursor]);
                            ReadOnlySpan<int> candidates = graph.GetAmbiguousCandidateNodes(ambigEdge.AuxIndex);
                            if (frame.AmbigCursor < candidates.Length)
                            {
                                neighbor = candidates[frame.AmbigCursor++];
                                hasNeighbor = true;
                            }
                            else
                            {
                                frame.AmbigCursor = -1;
                                frame.EdgeCursor++;
                            }

                            continue;
                        }

                        if (frame.EdgeCursor >= outgoing.Length)
                        {
                            break;
                        }

                        int edgeId = outgoing[frame.EdgeCursor];
                        ref readonly CompactEdgeRecord edge = ref graph.GetEdge(edgeId);
                        if (!edge.Matches(in filter) || (ignoreStructuralBackLinks && edge.IsStructuralBackLink))
                        {
                            frame.EdgeCursor++;
                            continue;
                        }

                        if (edge.TargetNode >= 0)
                        {
                            neighbor = edge.TargetNode;
                            hasNeighbor = true;
                            if (filter.IncludeAmbiguous && edge.HasAmbiguousCandidates)
                            {
                                frame.AmbigCursor = 0;
                            }
                            else
                            {
                                frame.EdgeCursor++;
                            }
                        }
                        else if (filter.IncludeAmbiguous && edge.HasAmbiguousCandidates)
                        {
                            frame.AmbigCursor = 0;
                        }
                        else
                        {
                            frame.EdgeCursor++;
                        }
                    }

                    if (hasNeighbor)
                    {
                        if (neighbor == node)
                        {
                            selfLoops.TryAdd(node);
                        }

                        if (disc[neighbor] == -1)
                        {
                            disc[neighbor] = nextIndex;
                            low[neighbor] = nextIndex;
                            nextIndex++;
                            tarjanStack[tarjanTop++] = neighbor;
                            onStack.TryAdd(neighbor);
                            if (callTop == callStack.Length)
                            {
                                callStack = GrowTarjanStack(callStack);
                            }

                            callStack[callTop++] = new TarjanFrame(neighbor);
                        }
                        else if (onStack.Contains(neighbor) && disc[neighbor] < low[node])
                        {
                            low[node] = disc[neighbor];
                        }

                        continue;
                    }

                    if (low[node] == disc[node])
                    {
                        int compId = componentCount++;
                        int size = 0;
                        bool hasSelfLoop = false;
                        while (true)
                        {
                            int member = tarjanStack[--tarjanTop];
                            onStack.Remove(member);
                            nodeToComponent[member] = compId;
                            size++;
                            if (selfLoops.Contains(member))
                            {
                                hasSelfLoop = true;
                            }

                            if (member == node)
                            {
                                break;
                            }
                        }

                        if (size > 1 || hasSelfLoop)
                        {
                            cyclicComponents.TryAdd(compId);
                        }
                    }

                    callTop--;
                    if (callTop > 0)
                    {
                        int parent = callStack[callTop - 1].Node;
                        if (low[node] < low[parent])
                        {
                            low[parent] = low[node];
                        }
                    }
                }
            }
        }
        finally
        {
            if (disc is not null)
            {
                ArrayPool<int>.Shared.Return(disc, clearArray: false);
            }

            if (low is not null)
            {
                ArrayPool<int>.Shared.Return(low, clearArray: false);
            }

            if (tarjanStack is not null)
            {
                ArrayPool<int>.Shared.Return(tarjanStack, clearArray: false);
            }

            if (callStack is not null)
            {
                ArrayPool<TarjanFrame>.Shared.Return(callStack, clearArray: false);
            }

            onStack.Dispose();
            selfLoops.Dispose();
        }

        int[] componentOffsets = new int[componentCount + 1];
        for (int node = 0; node < nodeCount; node++)
        {
            componentOffsets[nodeToComponent[node] + 1]++;
        }

        for (int comp = 0; comp < componentCount; comp++)
        {
            componentOffsets[comp + 1] += componentOffsets[comp];
        }

        int[] componentNodes = new int[nodeCount];
        int[] cursor = ArrayPool<int>.Shared.Rent(componentCount);
        try
        {
            Array.Copy(componentOffsets, 0, cursor, 0, componentCount);
            for (int node = 0; node < nodeCount; node++)
            {
                int compId = nodeToComponent[node];
                componentNodes[cursor[compId]++] = node;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(cursor, clearArray: false);
        }

        return new CompactSccResult(nodeToComponent, componentOffsets, componentNodes, cyclicComponents);
    }

    private static void ValidateTraversalInputs(
        CompactDirectedGraph graph,
        ReadOnlySpan<int> startNodes,
        int maxDepth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(maxDepth);

        for (int i = 0; i < startNodes.Length; i++)
        {
            int node = startNodes[i];
            if ((uint)node >= (uint)graph.NodeCount)
            {
                throw new ArgumentOutOfRangeException(nameof(startNodes), node, "Start node is outside graph bounds.");
            }
        }
    }

    private static void RunBfsPooled(
        CompactDirectedGraph graph,
        ReadOnlySpan<int> startNodes,
        GraphTraversalDirection direction,
        in CompactEdgeFilter filter,
        ref PooledBitSet visited,
        int maxDepth,
        CancellationToken cancellationToken)
    {
        if (startNodes.IsEmpty)
        {
            return;
        }

        bool trackDepth = maxDepth < int.MaxValue;
        int initialQueueCapacity = Math.Max(startNodes.Length, 16);
        int[]? nodeQueue = null;
        int[]? depthQueue = null;
        int head = 0;
        int count = 0;
        int processed = 0;

        try
        {
            nodeQueue = ArrayPool<int>.Shared.Rent(initialQueueCapacity);
            depthQueue = trackDepth ? ArrayPool<int>.Shared.Rent(initialQueueCapacity) : null;
            for (int i = 0; i < startNodes.Length; i++)
            {
                int node = startNodes[i];
                if (visited.TryAdd(node))
                {
                    Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, node, 0);
                }
            }

            if (maxDepth == 0)
            {
                return;
            }

            while (count > 0)
            {
                if ((processed++ & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                int current = nodeQueue[head];
                int depth = depthQueue is not null ? depthQueue[head] : 0;
                head++;
                if (head == nodeQueue.Length)
                {
                    head = 0;
                }

                count--;

                if (trackDepth && depth >= maxDepth)
                {
                    continue;
                }

                int nextDepth = depth + 1;
                if (direction == GraphTraversalDirection.Outgoing)
                {
                    ReadOnlySpan<int> outgoing = graph.GetOutgoingEdgeIds(current);
                    for (int i = 0; i < outgoing.Length; i++)
                    {
                        ref readonly CompactEdgeRecord edge = ref graph.GetEdge(outgoing[i]);
                        if (!edge.Matches(in filter))
                        {
                            continue;
                        }

                        if (edge.TargetNode >= 0 && visited.TryAdd(edge.TargetNode))
                        {
                            Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, edge.TargetNode, nextDepth);
                        }

                        if (filter.IncludeAmbiguous && edge.HasAmbiguousCandidates)
                        {
                            ReadOnlySpan<int> candidates = graph.GetAmbiguousCandidateNodes(edge.AuxIndex);
                            for (int j = 0; j < candidates.Length; j++)
                            {
                                int candidate = candidates[j];
                                if (visited.TryAdd(candidate))
                                {
                                    Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, candidate, nextDepth);
                                }
                            }
                        }
                    }
                }
                else
                {
                    ReadOnlySpan<int> incoming = graph.GetIncomingEdgeIds(current);
                    for (int i = 0; i < incoming.Length; i++)
                    {
                        ref readonly CompactEdgeRecord edge = ref graph.GetEdge(incoming[i]);
                        if (!edge.Matches(in filter))
                        {
                            continue;
                        }

                        if (visited.TryAdd(edge.SourceNode))
                        {
                            Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, edge.SourceNode, nextDepth);
                        }
                    }

                    if (filter.IncludeAmbiguous)
                    {
                        ReadOnlySpan<int> ambigIncoming = graph.GetAmbiguousIncomingEdgeIds(current);
                        for (int i = 0; i < ambigIncoming.Length; i++)
                        {
                            ref readonly CompactEdgeRecord edge = ref graph.GetEdge(ambigIncoming[i]);
                            if (!edge.Matches(in filter))
                            {
                                continue;
                            }

                            if (visited.TryAdd(edge.SourceNode))
                            {
                                Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, edge.SourceNode, nextDepth);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            if (nodeQueue is not null)
            {
                ArrayPool<int>.Shared.Return(nodeQueue, clearArray: false);
            }

            if (depthQueue is not null)
            {
                ArrayPool<int>.Shared.Return(depthQueue, clearArray: false);
            }
        }
    }

    private static void RunBfsPersistent(
        CompactDirectedGraph graph,
        ReadOnlySpan<int> startNodes,
        GraphTraversalDirection direction,
        in CompactEdgeFilter filter,
        CompactBitSet visited,
        int[]? parentEdgeIds,
        int[]? parentNodeIds,
        int[]? distances,
        int maxDepth,
        CancellationToken cancellationToken)
    {
        if (startNodes.IsEmpty)
        {
            return;
        }

        bool trackDepth = maxDepth < int.MaxValue || distances is not null;
        int initialQueueCapacity = Math.Max(startNodes.Length, 16);
        int[]? nodeQueue = null;
        int[]? depthQueue = null;
        int head = 0;
        int count = 0;
        int processed = 0;

        try
        {
            nodeQueue = ArrayPool<int>.Shared.Rent(initialQueueCapacity);
            depthQueue = trackDepth ? ArrayPool<int>.Shared.Rent(initialQueueCapacity) : null;
            for (int i = 0; i < startNodes.Length; i++)
            {
                int node = startNodes[i];
                if (visited.TryAdd(node))
                {
                    if (distances is not null)
                    {
                        distances[node] = 0;
                    }

                    Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, node, 0);
                }
            }

            if (maxDepth == 0)
            {
                return;
            }

            while (count > 0)
            {
                if ((processed++ & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                int current = nodeQueue[head];
                int depth = depthQueue is not null ? depthQueue[head] : 0;
                head++;
                if (head == nodeQueue.Length)
                {
                    head = 0;
                }

                count--;

                if (maxDepth < int.MaxValue && depth >= maxDepth)
                {
                    continue;
                }

                int nextDepth = depth + 1;
                if (direction == GraphTraversalDirection.Outgoing)
                {
                    ReadOnlySpan<int> outgoing = graph.GetOutgoingEdgeIds(current);
                    for (int i = 0; i < outgoing.Length; i++)
                    {
                        int edgeId = outgoing[i];
                        ref readonly CompactEdgeRecord edge = ref graph.GetEdge(edgeId);
                        if (!edge.Matches(in filter))
                        {
                            continue;
                        }

                        if (edge.TargetNode >= 0 && visited.TryAdd(edge.TargetNode))
                        {
                            if (parentEdgeIds is not null)
                            {
                                parentEdgeIds[edge.TargetNode] = edgeId;
                            }

                            if (parentNodeIds is not null)
                            {
                                parentNodeIds[edge.TargetNode] = current;
                            }

                            if (distances is not null)
                            {
                                distances[edge.TargetNode] = nextDepth;
                            }

                            Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, edge.TargetNode, nextDepth);
                        }

                        if (filter.IncludeAmbiguous && edge.HasAmbiguousCandidates)
                        {
                            ReadOnlySpan<int> candidates = graph.GetAmbiguousCandidateNodes(edge.AuxIndex);
                            for (int j = 0; j < candidates.Length; j++)
                            {
                                int candidate = candidates[j];
                                if (visited.TryAdd(candidate))
                                {
                                    if (parentEdgeIds is not null)
                                    {
                                        parentEdgeIds[candidate] = edgeId;
                                    }

                                    if (parentNodeIds is not null)
                                    {
                                        parentNodeIds[candidate] = current;
                                    }

                                    if (distances is not null)
                                    {
                                        distances[candidate] = nextDepth;
                                    }

                                    Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, candidate, nextDepth);
                                }
                            }
                        }
                    }
                }
                else
                {
                    ReadOnlySpan<int> incoming = graph.GetIncomingEdgeIds(current);
                    for (int i = 0; i < incoming.Length; i++)
                    {
                        int edgeId = incoming[i];
                        ref readonly CompactEdgeRecord edge = ref graph.GetEdge(edgeId);
                        if (!edge.Matches(in filter))
                        {
                            continue;
                        }

                        if (visited.TryAdd(edge.SourceNode))
                        {
                            if (parentEdgeIds is not null)
                            {
                                parentEdgeIds[edge.SourceNode] = edgeId;
                            }

                            if (parentNodeIds is not null)
                            {
                                parentNodeIds[edge.SourceNode] = current;
                            }

                            if (distances is not null)
                            {
                                distances[edge.SourceNode] = nextDepth;
                            }

                            Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, edge.SourceNode, nextDepth);
                        }
                    }

                    if (filter.IncludeAmbiguous)
                    {
                        ReadOnlySpan<int> ambigIncoming = graph.GetAmbiguousIncomingEdgeIds(current);
                        for (int i = 0; i < ambigIncoming.Length; i++)
                        {
                            int edgeId = ambigIncoming[i];
                            ref readonly CompactEdgeRecord edge = ref graph.GetEdge(edgeId);
                            if (!edge.Matches(in filter))
                            {
                                continue;
                            }

                            if (visited.TryAdd(edge.SourceNode))
                            {
                                if (parentEdgeIds is not null)
                                {
                                    parentEdgeIds[edge.SourceNode] = edgeId;
                                }

                                if (parentNodeIds is not null)
                                {
                                    parentNodeIds[edge.SourceNode] = current;
                                }

                                if (distances is not null)
                                {
                                    distances[edge.SourceNode] = nextDepth;
                                }

                                Enqueue(ref nodeQueue, ref depthQueue, ref head, ref count, edge.SourceNode, nextDepth);
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            if (nodeQueue is not null)
            {
                ArrayPool<int>.Shared.Return(nodeQueue, clearArray: false);
            }

            if (depthQueue is not null)
            {
                ArrayPool<int>.Shared.Return(depthQueue, clearArray: false);
            }
        }
    }

    private static void Enqueue(
        ref int[] nodeQueue,
        ref int[]? depthQueue,
        ref int head,
        ref int count,
        int node,
        int depth)
    {
        if (count == nodeQueue.Length)
        {
            int newLength = (int)Math.Min((long)nodeQueue.Length * 2, Array.MaxLength);
            int[]? newNodes = null;
            int[]? newDepths = null;
            bool committed = false;
            try
            {
                newNodes = ArrayPool<int>.Shared.Rent(newLength);
                newDepths = depthQueue is not null ? ArrayPool<int>.Shared.Rent(newNodes.Length) : null;

                int firstPart = nodeQueue.Length - head;
                Array.Copy(nodeQueue, head, newNodes, 0, firstPart);
                if (head > 0)
                {
                    Array.Copy(nodeQueue, 0, newNodes, firstPart, head);
                }

                if (depthQueue is not null && newDepths is not null)
                {
                    Array.Copy(depthQueue, head, newDepths, 0, firstPart);
                    if (head > 0)
                    {
                        Array.Copy(depthQueue, 0, newDepths, firstPart, head);
                    }

                    ArrayPool<int>.Shared.Return(depthQueue, clearArray: false);
                    depthQueue = newDepths;
                }

                ArrayPool<int>.Shared.Return(nodeQueue, clearArray: false);
                nodeQueue = newNodes;
                head = 0;
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    if (newNodes is not null)
                    {
                        ArrayPool<int>.Shared.Return(newNodes, clearArray: false);
                    }

                    if (newDepths is not null)
                    {
                        ArrayPool<int>.Shared.Return(newDepths, clearArray: false);
                    }
                }
            }
        }

        int tail = head + count;
        if (tail >= nodeQueue.Length)
        {
            tail -= nodeQueue.Length;
        }

        nodeQueue[tail] = node;
        if (depthQueue is not null)
        {
            depthQueue[tail] = depth;
        }

        count++;
    }

    private static void ProcessSimplePathCandidate(
        int candidateNode,
        int edgeId,
        int parentIndex,
        int depth,
        int targetNode,
        ref PathEntry[] entries,
        ref int tail,
        List<int[]> results)
    {
        if (candidateNode == targetNode)
        {
            int[] path = new int[depth];
            path[depth - 1] = edgeId;
            int cursor = parentIndex;
            for (int pos = depth - 2; pos >= 0; pos--)
            {
                path[pos] = entries[cursor].EdgeId;
                cursor = entries[cursor].ParentIndex;
            }

            results.Add(path);
            return;
        }

        if (IsNodeOnPath(entries, parentIndex, candidateNode))
        {
            return;
        }

        if (tail == entries.Length)
        {
            int newLength = (int)Math.Min((long)entries.Length * 2, Array.MaxLength);
            PathEntry[] grown = ArrayPool<PathEntry>.Shared.Rent(newLength);
            Array.Copy(entries, 0, grown, 0, tail);
            ArrayPool<PathEntry>.Shared.Return(entries, clearArray: false);
            entries = grown;
        }

        entries[tail++] = new PathEntry(candidateNode, edgeId, parentIndex, depth);
    }

    private static bool IsNodeOnPath(PathEntry[] entries, int parentIndex, int candidateNode)
    {
        for (int cursor = parentIndex; cursor >= 0; cursor = entries[cursor].ParentIndex)
        {
            if (entries[cursor].NodeId == candidateNode)
            {
                return true;
            }
        }

        return false;
    }

    private static TarjanFrame[] GrowTarjanStack(TarjanFrame[] current)
    {
        int newLength = (int)Math.Min((long)current.Length * 2, Array.MaxLength);
        TarjanFrame[] grown = ArrayPool<TarjanFrame>.Shared.Rent(newLength);
        Array.Copy(current, 0, grown, 0, current.Length);
        ArrayPool<TarjanFrame>.Shared.Return(current, clearArray: false);
        return grown;
    }
}
