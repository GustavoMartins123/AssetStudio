#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Indexing;
using AssetStudio.Indexing.Graph;
using AssetStudio.Modding;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class DependencyGraphAndDiffOptimizationTests
{
    [Fact]
    public void CompactDirectedGraph_OneMillionEdges_MatchesDegreesCountsMemoryAndPartitionReplacement()
    {
        const int nodeCount = 100_000;
        const int edgeCount = 1_000_000;
        const int partitionCount = 10;

        var builder = new CompactDirectedGraphBuilder(initialEdgeCapacity: edgeCount, trackPartitions: true);
        var expectedOutDegree = new int[nodeCount];
        var expectedInDegree = new int[nodeCount];
        var expectedAmbigReverse = new Dictionary<int, int>();

        int expectedProven = 0;
        int expectedHeuristic = 0;
        int expectedAmbiguous = 0;
        int expectedMissing = 0;
        int expectedIncompatible = 0;
        int expectedCircular = 0;

        int trackedAmbigSource = -1;
        int trackedAmbigPartition = -1;
        int[] trackedAmbigCandidates = Array.Empty<int>();
        var untouchedPartition2Edges = new List<(int Source, int Target, int LabelId, byte Packed, ushort Confidence)>();

        for (int i = 0; i < edgeCount; i++)
        {
            int src = i % nodeCount;
            int dst = (int)(((long)i * 7 + 13) % nodeCount);
            int labelId = i % 16;
            int partition = i % partitionCount;
            int mod = i % 20;

            CompactEdgeRecord edge;
            if (mod == 0)
            {
                edge = new CompactEdgeRecord(src, dst, labelId, CompactEvidenceKind.HeuristicMatch, CompactResolutionStatus.Resolved, confidenceBasisPoints: 6000);
                builder.AddEdge(in edge, partition);
                expectedOutDegree[src]++;
                expectedInDegree[dst]++;
                expectedHeuristic++;
            }
            else if (mod == 1)
            {
                edge = new CompactEdgeRecord(src, -1, labelId, CompactEvidenceKind.ExternalFileReference, CompactResolutionStatus.Missing, confidenceBasisPoints: 0);
                builder.AddEdge(in edge, partition);
                expectedOutDegree[src]++;
                expectedMissing++;
            }
            else if (mod == 2 && i < 200)
            {
                int c0 = (dst + 1) % nodeCount;
                int c1 = (dst + 2) % nodeCount;
                var candidates = c0 < c1 ? new[] { c0, c1 } : new[] { c1, c0 };
                edge = new CompactEdgeRecord(src, -1, labelId, CompactEvidenceKind.ExternalFileReference, CompactResolutionStatus.Ambiguous, confidenceBasisPoints: 5000);
                builder.AddAmbiguousEdge(edge, candidates, partition);
                expectedOutDegree[src]++;
                expectedAmbiguous++;
                for (int c = 0; c < candidates.Length; c++)
                {
                    expectedAmbigReverse[candidates[c]] = expectedAmbigReverse.GetValueOrDefault(candidates[c]) + 1;
                }

                if (trackedAmbigSource < 0 && partition != 3)
                {
                    trackedAmbigSource = src;
                    trackedAmbigPartition = partition;
                    trackedAmbigCandidates = candidates;
                }
            }
            else if (mod == 3)
            {
                edge = new CompactEdgeRecord(src, dst, labelId, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Incompatible, confidenceBasisPoints: 0);
                builder.AddEdge(in edge, partition);
                expectedOutDegree[src]++;
                expectedInDegree[dst]++;
                expectedIncompatible++;
            }
            else if (mod == 4)
            {
                edge = new CompactEdgeRecord(src, dst, labelId, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Circular, confidenceBasisPoints: 10000);
                builder.AddEdge(in edge, partition);
                expectedOutDegree[src]++;
                expectedInDegree[dst]++;
                expectedCircular++;
            }
            else
            {
                edge = new CompactEdgeRecord(src, dst, labelId, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved);
                builder.AddEdge(in edge, partition);
                expectedOutDegree[src]++;
                expectedInDegree[dst]++;
                expectedProven++;
            }

            if (partition == 2 && untouchedPartition2Edges.Count < 64 && mod >= 5)
            {
                untouchedPartition2Edges.Add((src, dst, labelId, edge.PackedKindAndStatus, edge.ConfidenceBasisPoints));
            }
        }

        var graph = builder.Build(nodeCount);

        Assert.Equal(nodeCount, graph.NodeCount);
        Assert.Equal(edgeCount, graph.EdgeCount);
        Assert.True(graph.HasPartitions);

        double bytesPerEdge = graph.EstimatedMemoryBytes / (double)edgeCount;
        Assert.True(bytesPerEdge < 48.0, $"Expected compact CSR under 48 B/edge, got {bytesPerEdge:F2} B/edge.");

        graph.CountEdgesByClassification(out int proven, out int heuristic, out int ambiguous, out int missing, out int incompatible, out int circular);
        Assert.Equal(expectedProven, proven);
        Assert.Equal(expectedHeuristic, heuristic);
        Assert.Equal(expectedAmbiguous, ambiguous);
        Assert.Equal(expectedMissing, missing);
        Assert.Equal(expectedIncompatible, incompatible);
        Assert.Equal(expectedCircular, circular);

        for (int n = 0; n < nodeCount; n++)
        {
            Assert.Equal(expectedOutDegree[n], graph.GetOutgoingEdgeIds(n).Length);
            Assert.Equal(expectedInDegree[n], graph.GetIncomingEdgeIds(n).Length);
        }

        Assert.True(trackedAmbigSource >= 0);
        foreach (var kv in expectedAmbigReverse)
        {
            var ambigIncoming = graph.GetAmbiguousIncomingEdgeIds(kv.Key);
            Assert.Equal(kv.Value, ambigIncoming.Length);
        }

        bool foundTrackedAmbig = false;
        var srcOutgoing = graph.GetOutgoingEdgeIds(trackedAmbigSource);
        for (int i = 0; i < srcOutgoing.Length; i++)
        {
            ref readonly var e = ref graph.GetEdge(srcOutgoing[i]);
            if (e.HasAmbiguousCandidates && graph.GetEdgePartition(srcOutgoing[i]) == trackedAmbigPartition)
            {
                var cands = graph.GetAmbiguousCandidateNodes(e.AuxIndex);
                Assert.Equal(trackedAmbigCandidates, cands.ToArray());
                foundTrackedAmbig = true;
                break;
            }
        }
        Assert.True(foundTrackedAmbig);

        var replacementEdges = new[]
        {
            new CompactEdgeRecord(0, 1, 99, CompactEvidenceKind.TypeTreeReference, CompactResolutionStatus.Resolved, confidenceBasisPoints: 9500),
            new CompactEdgeRecord(1, 2, 100, CompactEvidenceKind.HeuristicMatch, CompactResolutionStatus.Resolved, confidenceBasisPoints: 4000)
        };
        var replacementPartitions = new[] { 3, 3 };
        var replaced = graph.BuildWithPartitionReplacement(
            nodeCount,
            new[] { 3 },
            replacementEdges,
            replacementPartitions);

        int expectedReplacedCount = edgeCount - (edgeCount / partitionCount) + replacementEdges.Length;
        Assert.Equal(expectedReplacedCount, replaced.EdgeCount);

        int p3Count = 0;
        var seenP2 = new HashSet<(int Source, int Target, int LabelId, byte Packed, ushort Confidence)>();
        bool preservedTrackedAmbig = false;
        for (int edgeId = 0; edgeId < replaced.EdgeCount; edgeId++)
        {
            int part = replaced.GetEdgePartition(edgeId);
            ref readonly var e = ref replaced.GetEdge(edgeId);
            if (part == 3)
            {
                p3Count++;
            }
            else if (part == 2)
            {
                seenP2.Add((e.SourceNode, e.TargetNode, e.LabelId, e.PackedKindAndStatus, e.ConfidenceBasisPoints));
            }

            if (part == trackedAmbigPartition && e.SourceNode == trackedAmbigSource && e.HasAmbiguousCandidates)
            {
                Assert.Equal(trackedAmbigCandidates, replaced.GetAmbiguousCandidateNodes(e.AuxIndex).ToArray());
                preservedTrackedAmbig = true;
            }
        }

        Assert.Equal(replacementEdges.Length, p3Count);
        Assert.True(preservedTrackedAmbig);
        foreach (var sample in untouchedPartition2Edges)
        {
            Assert.Contains(sample, seenP2);
        }
    }

    [Fact]
    public void CompactNodeIdTable_HandlesNegativeBoundariesAndDynamicGrowth()
    {
        var table = new CompactNodeIdTable();
        var boundaryKeys = new (int ScopeId, long PathId)[]
        {
            (0, long.MinValue),
            (0, -1L),
            (0, 0L),
            (0, long.MaxValue),
            (-5, long.MinValue),
            (-1, -1L),
            (int.MaxValue, long.MinValue),
            (int.MaxValue, -1L)
        };

        var assigned = new Dictionary<(int, long), int>();
        foreach (var key in boundaryKeys)
        {
            int id = table.GetOrAdd(key.ScopeId, key.PathId);
            assigned[key] = id;
            Assert.Equal(id, table.GetOrAdd(key.ScopeId, key.PathId));
        }

        for (int i = 0; i < 2500; i++)
        {
            int scopeId = (i % 13) - 6;
            long pathId = ((long)i * -2654435761L) ^ (i * 17L);
            if (!assigned.ContainsKey((scopeId, pathId)))
            {
                assigned[(scopeId, pathId)] = table.GetOrAdd(scopeId, pathId);
            }
        }

        table.TrimExcess();
        Assert.Equal(assigned.Count, table.Count);

        foreach (var (key, expectedId) in assigned)
        {
            Assert.True(table.TryGetNodeId(key.Item1, key.Item2, out int foundId));
            Assert.Equal(expectedId, foundId);
            Assert.Equal(key, table.GetKey(foundId));
            Assert.Equal(key.Item1, table.GetScopeId(foundId));
            Assert.Equal(key.Item2, table.GetPathId(foundId));
        }

        Assert.False(table.TryGetNodeId(42, 42, out int missingId));
        Assert.Equal(-1, missingId);

        var scopeCopy = table.CopyScopeIds();
        var pathCopy = table.CopyPathIds();
        var rebuilt = CompactNodeIdTable.FromArrays(scopeCopy, pathCopy);
        Assert.Equal(table.Count, rebuilt.Count);
        foreach (var (key, expectedId) in assigned)
        {
            Assert.True(rebuilt.TryGetNodeId(key.Item1, key.Item2, out int rebuiltId));
            Assert.Equal(expectedId, rebuiltId);
        }

        Assert.Throws<ArgumentException>(() =>
            CompactNodeIdTable.FromArrays(new[] { 0, 0 }, new[] { long.MinValue, long.MinValue }));
    }

    [Fact]
    public void CompactBitSetAndPooledBitSet_RespectWordBoundariesSetOpsAndEnumeration()
    {
        int[] bitsA = { 0, 1, 62, 63, 64, 65, 127, 128, 191, 192 };
        int[] bitsB = { 63, 64, 126, 127, 128, 255 };

        var setA = new CompactBitSet();
        var setB = new CompactBitSet(1);
        foreach (int b in bitsA)
        {
            Assert.True(setA.TryAdd(b));
            Assert.False(setA.TryAdd(b));
        }
        foreach (int b in bitsB)
        {
            Assert.True(setB.TryAdd(b));
        }

        Assert.Equal(bitsA.Length, setA.Count);
        Assert.True(setA.Contains(63));
        Assert.True(setA.Contains(64));
        Assert.False(setA.Contains(61));
        Assert.False(setA.Contains(-1));

        var enumerated = new List<int>();
        foreach (int bit in setA)
        {
            enumerated.Add(bit);
        }
        Assert.Equal(bitsA, enumerated);
        Assert.Equal(bitsA, setA.ToSortedArray());

        var union = new CompactBitSet();
        union.UnionWith(setA);
        union.UnionWith(setB);
        var expectedUnion = bitsA.Union(bitsB).OrderBy(x => x).ToArray();
        Assert.Equal(expectedUnion.Length, union.Count);
        Assert.Equal(expectedUnion, union.ToSortedArray());

        var intersection = new CompactBitSet();
        intersection.UnionWith(setA);
        intersection.IntersectWith(setB);
        var expectedIntersection = bitsA.Intersect(bitsB).OrderBy(x => x).ToArray();
        Assert.Equal(expectedIntersection.Length, intersection.Count);
        Assert.Equal(expectedIntersection, intersection.ToSortedArray());

        Assert.True(setA.Remove(64));
        Assert.False(setA.Remove(64));
        Assert.False(setA.Contains(64));
        Assert.True(setA.Contains(63));
        Assert.Equal(bitsA.Length - 1, setA.Count);

        var pooled = new PooledBitSet(8);
        try
        {
            foreach (int b in bitsA)
            {
                Assert.True(pooled.TryAdd(b));
            }
            Assert.Equal(bitsA.Length, pooled.Count());
            Assert.True(pooled.Contains(63));
            Assert.True(pooled.Contains(64));
            Assert.True(pooled.Remove(63));
            Assert.False(pooled.Contains(63));
            Assert.Equal(bitsA.Length - 1, pooled.Count());

            var page = new List<int>();
            pooled.CopyPageTo(offset: 2, limit: 4, page, out int totalCount);
            Assert.Equal(bitsA.Length - 1, totalCount);
            Assert.Equal(bitsA.Where(x => x != 63).Skip(2).Take(4).ToArray(), page.ToArray());

            var all = new List<int>();
            pooled.CopySetBitsTo(all);
            Assert.Equal(bitsA.Where(x => x != 63).ToArray(), all.ToArray());
        }
        finally
        {
            pooled.Dispose();
        }
    }

    [Fact]
    public void CompactGraphAlgorithms_DeepLinearChainCyclesAndSelfLoop_RunIterativelyWithExactResults()
    {
        const int chainLength = 25_000;
        const int cycleBase = chainLength;
        const int selfLoopNode = cycleBase + 3;
        const int backLinkA = selfLoopNode + 1;
        const int backLinkB = backLinkA + 1;
        const int isolatedNode = backLinkB + 1;
        const int nodeCount = isolatedNode + 1;

        var builder = new CompactDirectedGraphBuilder(initialEdgeCapacity: chainLength + 8);
        for (int i = 0; i < chainLength - 1; i++)
        {
            builder.AddEdge(new CompactEdgeRecord(i, i + 1, 0, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved));
        }

        int cycleEdge0 = builder.AddEdge(new CompactEdgeRecord(cycleBase, cycleBase + 1, 1, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved));
        int cycleEdge1 = builder.AddEdge(new CompactEdgeRecord(cycleBase + 1, cycleBase + 2, 1, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved));
        int cycleEdge2 = builder.AddEdge(new CompactEdgeRecord(cycleBase + 2, cycleBase, 1, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved));
        int selfLoopEdge = builder.AddEdge(new CompactEdgeRecord(selfLoopNode, selfLoopNode, 2, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved));

        int forwardLinkEdge = builder.AddEdge(new CompactEdgeRecord(backLinkA, backLinkB, 3, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved));
        int structuralBackEdge = builder.AddEdge(new CompactEdgeRecord(
            backLinkB,
            backLinkA,
            4,
            CompactEvidenceKind.SerializedPPtr,
            CompactResolutionStatus.Resolved,
            flags: CompactEdgeFlags.IsStructuralBackLink));

        var graph = builder.Build(nodeCount);
        var filter = CompactEdgeFilter.ProvenOnly;

        int[] reachable = CompactGraphAlgorithms.CollectTransitiveReachable(
            graph,
            new[] { 0 },
            GraphTraversalDirection.Outgoing,
            in filter);
        Assert.Equal(chainLength - 1, reachable.Length);
        Assert.Equal(1, reachable[0]);
        Assert.Equal(chainLength - 1, reachable[^1]);

        var parentEdges = new int[nodeCount];
        var parentNodes = new int[nodeCount];
        var distances = new int[nodeCount];
        var visited = CompactGraphAlgorithms.FindShortestPathsToAll(
            graph,
            new[] { 0 },
            GraphTraversalDirection.Outgoing,
            in filter,
            parentEdges,
            parentNodes,
            distances);
        Assert.Equal(chainLength - 1, visited.Count);
        Assert.Equal(chainLength - 1, distances[chainLength - 1]);

        var path = new List<int>(chainLength - 1);
        CompactGraphAlgorithms.ReconstructEdgePath(graph, chainLength - 1, parentEdges, GraphTraversalDirection.Outgoing, path);
        Assert.Equal(chainLength - 1, path.Count);
        Assert.Equal(0, path[0]);
        Assert.Equal(chainLength - 2, path[^1]);

        var sccNoBackLinks = CompactGraphAlgorithms.ComputeStronglyConnectedComponents(graph, in filter, ignoreStructuralBackLinks: true);
        Assert.Equal(nodeCount - 2, sccNoBackLinks.ComponentCount);
        Assert.Equal(2, sccNoBackLinks.CyclicComponentCount);
        Assert.True(sccNoBackLinks.IsNodeInCycle(cycleBase));
        Assert.True(sccNoBackLinks.IsNodeInCycle(cycleBase + 1));
        Assert.True(sccNoBackLinks.IsNodeInCycle(cycleBase + 2));
        Assert.True(sccNoBackLinks.IsNodeInCycle(selfLoopNode));
        Assert.False(sccNoBackLinks.IsNodeInCycle(0));
        Assert.False(sccNoBackLinks.IsNodeInCycle(chainLength - 1));
        Assert.False(sccNoBackLinks.IsNodeInCycle(backLinkA));
        Assert.False(sccNoBackLinks.IsNodeInCycle(backLinkB));
        Assert.False(sccNoBackLinks.IsNodeInCycle(isolatedNode));

        int cycleCompId = sccNoBackLinks.NodeToComponent[cycleBase];
        Assert.Equal(3, sccNoBackLinks.GetComponentSize(cycleCompId));
        var cycleEdgeIds = sccNoBackLinks.CollectCycleEdgeIds(graph, in filter, ignoreStructuralBackLinks: true);
        Assert.Equal(new[] { cycleEdge0, cycleEdge1, cycleEdge2, selfLoopEdge }, cycleEdgeIds.OrderBy(x => x).ToArray());

        var sccWithBackLinks = CompactGraphAlgorithms.ComputeStronglyConnectedComponents(graph, in filter, ignoreStructuralBackLinks: false);
        Assert.Equal(3, sccWithBackLinks.CyclicComponentCount);
        Assert.True(sccWithBackLinks.IsNodeInCycle(backLinkA));
        Assert.True(sccWithBackLinks.IsNodeInCycle(backLinkB));
        var cycleEdgesWithBack = sccWithBackLinks.CollectCycleEdgeIds(graph, in filter, ignoreStructuralBackLinks: false);
        Assert.Equal(
            new[] { cycleEdge0, cycleEdge1, cycleEdge2, selfLoopEdge, forwardLinkEdge, structuralBackEdge },
            cycleEdgesWithBack.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void AssetDependencyGraph_SccAndIsInCycle_IgnoreTransformStructuralBackLinks()
    {
        using var temp = new TempDir();
        string filePath = Path.Combine(temp.Root, "hierarchy.assets");
        var monoCycleTypeTree = BuildMonoBehaviourWithPPtrTypeTree("m_Next", "PPtr<$MonoBehaviour>");

        File.WriteAllBytes(filePath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(1, (int)ClassIDType.GameObject, EncodeGameObject("RootGo", new[] { 2L })),
                new SyntheticObj(2, (int)ClassIDType.Transform, EncodeTransform(1, new[] { 4L }, 0)),
                new SyntheticObj(3, (int)ClassIDType.GameObject, EncodeGameObject("ChildGo", new[] { 4L })),
                new SyntheticObj(4, (int)ClassIDType.Transform, EncodeTransform(3, Array.Empty<long>(), 2)),
                new SyntheticObj(40, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("loop_a", 0, 41), monoCycleTypeTree),
                new SyntheticObj(41, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("loop_b", 0, 40), monoCycleTypeTree),
                new SyntheticObj(50, (int)ClassIDType.Transform, EncodeTransform(0, Array.Empty<long>(), 50))
            }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(filePath);

        var graph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions
            {
                BaseDirectory = temp.Root,
                IncludeHierarchyParentBackLinks = true,
                IncludeComponentOwnerBackLinks = true
            });

        string scope = graph.GetFileScopeKey(manager.assetsFileList[0]);
        Assert.False(graph.IsInCycle(new ScopedAssetKey(scope, 1)));
        Assert.False(graph.IsInCycle(new ScopedAssetKey(scope, 2)));
        Assert.False(graph.IsInCycle(new ScopedAssetKey(scope, 3)));
        Assert.False(graph.IsInCycle(new ScopedAssetKey(scope, 4)));
        Assert.True(graph.IsInCycle(new ScopedAssetKey(scope, 40)));
        Assert.True(graph.IsInCycle(new ScopedAssetKey(scope, 41)));
        Assert.True(graph.IsInCycle(new ScopedAssetKey(scope, 50)));

        var cyclicComponents = graph.GetStronglyConnectedComponents(includeHeuristic: false, cyclicOnly: true);
        Assert.Equal(2, cyclicComponents.Count);
        Assert.Contains(cyclicComponents, c => c.Count == 2 && c.Any(n => n.Key.PathId == 40) && c.Any(n => n.Key.PathId == 41));
        Assert.Contains(cyclicComponents, c => c.Count == 1 && c[0].Key.PathId == 50);
    }

    [Fact]
    public void AssetDependencyGraph_PreservesExactClassificationsAndAmbiguousCandidates()
    {
        using var temp = new TempDir();
        string dupDir1 = Directory.CreateDirectory(Path.Combine(temp.Root, "dup_a")).FullName;
        string dupDir2 = Directory.CreateDirectory(Path.Combine(temp.Root, "dup_b")).FullName;
        string mainDir = Directory.CreateDirectory(Path.Combine(temp.Root, "main")).FullName;

        string dup1Path = Path.Combine(dupDir1, "shared_pack.assets");
        string dup2Path = Path.Combine(dupDir2, "shared_pack.assets");
        string mainPath = Path.Combine(mainDir, "scene.assets");

        File.WriteAllBytes(dup1Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(50, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("ambig_tex_1")),
                new SyntheticObj(777, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("heuristic_target"))
            }));
        File.WriteAllBytes(dup2Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(50, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("ambig_tex_2"))
            }));

        var monoCycleTypeTree = BuildMonoBehaviourWithPPtrTypeTree("m_Next", "PPtr<$MonoBehaviour>");
        File.WriteAllBytes(mainPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "test_mat",
                    shaderFileId: 0,
                    shaderPathId: 20,
                    texEnvs: new[]
                    {
                        ("_Albedo", 0, 21L),
                        ("_MainTex", 1, 50L),
                        ("_BumpMap", 2, 777L)
                    })),
                new SyntheticObj(20, (int)ClassIDType.TextAsset, EncodeTextAsset("wrong_type", "body")),
                new SyntheticObj(21, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("local_tex")),
                new SyntheticObj(40, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("cycle_x", 0, 41), monoCycleTypeTree),
                new SyntheticObj(41, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("cycle_y", 0, 40), monoCycleTypeTree)
            },
            externals: new[] { "shared_pack.assets", "missing_pack.assets" }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(dup1Path, dup2Path, mainPath);

        var graph = AssetDependencyGraph.Build(
            manager.assetsFileList,
            new DependencyGraphBuildOptions
            {
                BaseDirectory = temp.Root,
                IncludeHeuristicMatches = true
            });

        var matNode = Assert.Single(graph.FindNodesByName("test_mat", ClassIDType.Material));
        var deps = graph.GetDirectDependencies(matNode.Key, includeHeuristic: true);

        var provenEdge = Assert.Single(deps, e => e.RelationLabel == "_Albedo");
        Assert.True(provenEdge.IsProven);
        Assert.Equal(DependencyResolutionStatus.Resolved, provenEdge.ResolutionStatus);

        var incompatibleEdge = Assert.Single(deps, e => e.RelationLabel == "m_Shader");
        Assert.False(incompatibleEdge.IsProven);
        Assert.Equal(DependencyResolutionStatus.Incompatible, incompatibleEdge.ResolutionStatus);

        var ambiguousEdge = Assert.Single(deps, e => e.RelationLabel == "_MainTex");
        Assert.False(ambiguousEdge.IsProven);
        Assert.Equal(DependencyResolutionStatus.Ambiguous, ambiguousEdge.ResolutionStatus);
        Assert.Null(ambiguousEdge.Target);
        Assert.Equal(2, ambiguousEdge.CandidateTargets.Count);

        var missingEdge = Assert.Single(deps, e => e.RelationLabel == "_BumpMap" && e.ResolutionStatus == DependencyResolutionStatus.Missing);
        Assert.False(missingEdge.IsProven);
        Assert.Equal(DependencyEvidenceKind.ExternalFileReference, missingEdge.EvidenceKind);

        var heuristicEdge = Assert.Single(deps, e => e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch);
        Assert.Equal(DependencyResolutionStatus.Resolved, heuristicEdge.ResolutionStatus);
        Assert.False(heuristicEdge.IsProven);

        var cycleX = Assert.Single(graph.FindNodesByName("cycle_x", ClassIDType.MonoBehaviour));
        var cycleY = Assert.Single(graph.FindNodesByName("cycle_y", ClassIDType.MonoBehaviour));
        Assert.True(graph.IsInCycle(cycleX.Key));
        Assert.True(graph.IsInCycle(cycleY.Key));
        var circularEdge = Assert.Single(graph.GetDirectDependencies(cycleY.Key), e => e.ResolutionStatus == DependencyResolutionStatus.Circular);
        Assert.False(circularEdge.IsProven);
        Assert.Equal(cycleX.Key, circularEdge.Target);
    }

    [Fact]
    public async Task AssetDependencyEdge_LazyReason_RemainsExactAfterApplyDeltaAndUnderConcurrentReads()
    {
        using var temp = new TempDir();
        string dupDir1 = Directory.CreateDirectory(Path.Combine(temp.Root, "dup_a")).FullName;
        string dupDir2 = Directory.CreateDirectory(Path.Combine(temp.Root, "dup_b")).FullName;
        string uniqueExtDir = Directory.CreateDirectory(Path.Combine(temp.Root, "ext")).FullName;
        string mainDir = Directory.CreateDirectory(Path.Combine(temp.Root, "main")).FullName;
        string shiftedDir = Directory.CreateDirectory(Path.Combine(temp.Root, "aaa_shift")).FullName;

        string dup1Path = Path.Combine(dupDir1, "shared_pack.assets");
        string dup2Path = Path.Combine(dupDir2, "shared_pack.assets");
        string uniqueExtPath = Path.Combine(uniqueExtDir, "unique_ext.assets");
        string mainPath = Path.Combine(mainDir, "scene.assets");
        string shiftedPath = Path.Combine(shiftedDir, "shifted.assets");

        File.WriteAllBytes(dup1Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(50, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("ambig_tex_1")),
                new SyntheticObj(777, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("heuristic_target"))
            }));
        File.WriteAllBytes(dup2Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(50, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("ambig_tex_2"))
            }));
        File.WriteAllBytes(uniqueExtPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(90, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("cross_file_tex"))
            }));

        var monoCycleTypeTree = BuildMonoBehaviourWithPPtrTypeTree("m_Next", "PPtr<$MonoBehaviour>");
        File.WriteAllBytes(mainPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "test_mat",
                    shaderFileId: 0,
                    shaderPathId: 20,
                    texEnvs: new[]
                    {
                        ("_Albedo", 0, 21L),
                        ("_CrossTex", 3, 90L),
                        ("_MainTex", 1, 50L),
                        ("_BumpMap", 2, 777L)
                    })),
                new SyntheticObj(20, (int)ClassIDType.TextAsset, EncodeTextAsset("wrong_type", "body")),
                new SyntheticObj(21, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("local_tex")),
                new SyntheticObj(40, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("cycle_x", 0, 41), monoCycleTypeTree),
                new SyntheticObj(41, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithSinglePPtr("cycle_y", 0, 40), monoCycleTypeTree)
            },
            externals: new[] { "shared_pack.assets", "missing_pack.assets", "unique_ext.assets" }));

        using var initialManager = new AssetsManager { AutoLoadExternalDependencies = false };
        initialManager.LoadFiles(dup1Path, dup2Path, uniqueExtPath, mainPath);

        var graph = AssetDependencyGraph.Build(
            initialManager.assetsFileList,
            new DependencyGraphBuildOptions
            {
                BaseDirectory = temp.Root,
                IncludeHeuristicMatches = true
            });

        string dup1Scope = graph.GetFileScopeKey(initialManager.assetsFileList[0]);
        string uniqueExtScope = graph.GetFileScopeKey(initialManager.assetsFileList[2]);

        var eagerEdges = graph.Edges.ToList();
        var deferredAfterDeltaEdges = graph.Edges.ToList();
        const int concurrentRounds = 32;
        var concurrentEdgeBatches = new List<AssetDependencyEdge[]>(concurrentRounds);
        for (int round = 0; round < concurrentRounds; round++)
        {
            concurrentEdgeBatches.Add(graph.Edges.ToArray());
        }

        string[] expectedReasons = eagerEdges.Select(e => e.Reason).ToArray();
        Assert.NotEmpty(expectedReasons);
        Assert.All(expectedReasons, r => Assert.False(string.IsNullOrEmpty(r)));

        Assert.Contains(eagerEdges, e => e.EvidenceKind == DependencyEvidenceKind.SerializedPPtr && e.ResolutionStatus == DependencyResolutionStatus.Resolved && e.Reason.Contains("intra-file", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(eagerEdges, e => e.EvidenceKind == DependencyEvidenceKind.ExternalFileReference && e.ResolutionStatus == DependencyResolutionStatus.Resolved && e.Reason.Contains("unique_ext.assets", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(eagerEdges, e => e.ResolutionStatus == DependencyResolutionStatus.Missing && e.Reason.Contains("missing_pack.assets", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(eagerEdges, e => e.ResolutionStatus == DependencyResolutionStatus.Ambiguous && e.Reason.Contains("Ambiguous", StringComparison.Ordinal));
        Assert.Contains(eagerEdges, e => e.ResolutionStatus == DependencyResolutionStatus.Incompatible && e.Reason.Contains("incompatible", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(eagerEdges, e => e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch && e.Reason.Contains("Heuristic", StringComparison.Ordinal));
        Assert.Contains(eagerEdges, e => e.ResolutionStatus == DependencyResolutionStatus.Circular && e.Reason.Contains("Circular", StringComparison.Ordinal));

        File.WriteAllBytes(shiftedPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(1, (int)ClassIDType.TextAsset, EncodeTextAsset("shift_a", "a")),
                new SyntheticObj(2, (int)ClassIDType.TextAsset, EncodeTextAsset("shift_b", "b")),
                new SyntheticObj(3, (int)ClassIDType.TextAsset, EncodeTextAsset("shift_c", "c")),
                new SyntheticObj(4, (int)ClassIDType.TextAsset, EncodeTextAsset("shift_d", "d"))
            }));
        File.WriteAllBytes(mainPath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(100, (int)ClassIDType.TextAsset, EncodeTextAsset("replaced_main", "updated"))
            }));

        using var deltaManager = new AssetsManager { AutoLoadExternalDependencies = false };
        deltaManager.LoadFiles(shiftedPath, mainPath);

        int edgeCountBeforeDelta = graph.EdgeCount;
        graph.ApplyDelta(deltaManager.assetsFileList, removedFileScopeKeys: new[] { dup1Scope, uniqueExtScope });
        Assert.NotEqual(edgeCountBeforeDelta, graph.EdgeCount);

        Assert.Equal(expectedReasons.Length, deferredAfterDeltaEdges.Count);
        for (int i = 0; i < deferredAfterDeltaEdges.Count; i++)
        {
            string actual = deferredAfterDeltaEdges[i].Reason;
            Assert.False(string.IsNullOrEmpty(actual));
            Assert.Equal(expectedReasons[i], actual);
        }

        int readerCount = Math.Max(4, Environment.ProcessorCount);
        using var startGate = new ManualResetEventSlim(false);
        var tasks = new Task[readerCount];
        for (int r = 0; r < readerCount; r++)
        {
            int readerIndex = r;
            tasks[r] = Task.Run(() =>
            {
                startGate.Wait();
                for (int round = 0; round < concurrentRounds; round++)
                {
                    var batch = concurrentEdgeBatches[round];
                    for (int i = 0; i < batch.Length; i++)
                    {
                        int idx = (i + readerIndex) % batch.Length;
                        string actual = batch[idx].Reason;
                        Assert.False(string.IsNullOrEmpty(actual));
                        Assert.Equal(expectedReasons[idx], actual);
                    }
                }
            });
        }

        startGate.Set();
        await Task.WhenAll(tasks);
    }

    [Fact]
    public void AssetReferenceBrowser_And_DeduplicateAndSort_DoNotFabricateIsProvenFromMixedEdges()
    {
        var missingDirect = new AssetReferenceItem
        {
            AssetUniqueId = "shared.assets#55",
            Name = "TargetTex",
            AssetType = ClassIDType.Texture2D,
            PathId = 55,
            SerializedFileName = "shared.assets",
            Direction = AssetReferenceDirection.References,
            Relation = "m_MissingSlot",
            EvidenceKind = AssetReferenceEvidenceKind.DirectPPtr,
            ResolutionStatus = AssetReferenceResolutionStatus.Missing,
            IsResolved = false,
            Confidence = 0.0f
        };
        var heuristicResolved = new AssetReferenceItem
        {
            AssetUniqueId = "shared.assets#55",
            Name = "TargetTex",
            AssetType = ClassIDType.Texture2D,
            PathId = 55,
            SerializedFileName = "shared.assets",
            Direction = AssetReferenceDirection.References,
            Relation = "NameMatch",
            EvidenceKind = AssetReferenceEvidenceKind.Heuristic,
            ResolutionStatus = AssetReferenceResolutionStatus.Resolved,
            IsResolved = true,
            Confidence = 0.6f
        };

        foreach (var order in new[] { new[] { missingDirect, heuristicResolved }, new[] { heuristicResolved, missingDirect } })
        {
            using var browser = AssetReferenceBrowser.FromLoadedAssets(emit =>
            {
                foreach (var item in order)
                {
                    emit(item);
                }
            });

            var hit = Assert.Single(browser.ReadPages().Outgoing.Items);
            Assert.Equal(AssetReferenceEvidenceKind.Heuristic, hit.EvidenceKind);
            Assert.Equal(AssetReferenceResolutionStatus.Resolved, hit.ResolutionStatus);
            Assert.True(hit.IsResolved);
            Assert.False(hit.IsProven);
            Assert.Equal(0.6f, hit.Confidence, 4);
            Assert.Contains("m_MissingSlot", hit.Relation);
            Assert.Contains("NameMatch", hit.Relation);
        }

        using (var conflictBrowser = AssetReferenceBrowser.FromLoadedAssets(emit =>
        {
            emit(missingDirect);
            emit(new AssetReferenceItem
            {
                AssetUniqueId = missingDirect.AssetUniqueId,
                Name = missingDirect.Name,
                AssetType = missingDirect.AssetType,
                PathId = missingDirect.PathId,
                SerializedFileName = missingDirect.SerializedFileName,
                Direction = missingDirect.Direction,
                Relation = missingDirect.Relation,
                EvidenceKind = AssetReferenceEvidenceKind.Heuristic,
                ResolutionStatus = AssetReferenceResolutionStatus.Resolved,
                IsResolved = true,
                Confidence = 0.6f
            });
        }))
        {
            var resolved = Assert.Single(conflictBrowser.ReadPages().Outgoing.Items);
            Assert.Equal(AssetReferenceEvidenceKind.Heuristic, resolved.EvidenceKind);
            Assert.Equal(AssetReferenceResolutionStatus.Resolved, resolved.ResolutionStatus);
            Assert.True(resolved.IsResolved);
            Assert.False(resolved.IsProven);
            Assert.Equal(0.6f, resolved.Confidence, 4);
        }

        var selectedItem = new AssetItem(new AssetHandle
        {
            UniqueID = "owner.assets#1",
            SerializedFileName = "owner.assets",
            PathID = 1,
            Type = ClassIDType.Material,
            Name = "OwnerMat",
            ByteSize = 16
        });

        var snapshot = AssetReferencesService.BuildReferences(
            selectedItem,
            resolvedObject: null,
            new AssetReferencesQueryContext
            {
                SemanticCacheLoader = (_, _, outgoing, _) =>
                {
                    outgoing.Add(missingDirect);
                    outgoing.Add(heuristicResolved);
                }
            });

        var merged = Assert.Single(snapshot.References);
        Assert.Equal(AssetReferenceEvidenceKind.Heuristic, merged.EvidenceKind);
        Assert.Equal(AssetReferenceResolutionStatus.Resolved, merged.ResolutionStatus);
        Assert.True(merged.IsResolved);
        Assert.False(merged.IsProven);
        Assert.Equal(0.6f, merged.Confidence, 4);
        Assert.Contains("m_MissingSlot", merged.Relation);
        Assert.Contains("NameMatch", merged.Relation);
    }

    [Fact]
    public void SqliteReferenceBrowser_And_CompactSidecar_PreserveOnePercentConfidenceAndCaseInsensitiveParity()
    {
        using var root = new SqliteTempDir();
        string gameDir = Directory.CreateDirectory(Path.Combine(root.Path, "Game")).FullName;
        string assetFile = Path.Combine(gameDir, "parity.assets");
        File.WriteAllBytes(assetFile, new byte[64]);

        using var cache = new SQLiteProjectIndexCache(Path.Combine(root.Path, "Cache"));
        var scan = ProjectScanner.ScanFolder(gameDir);
        string signature = cache.GetFolderSignature(scan);

        var handles = new List<AssetHandle>
        {
            MakeHandle("parity.assets#1", assetFile, 1, ClassIDType.Animator, "HeroAnimator"),
            MakeHandle("parity.assets#2", assetFile, 2, ClassIDType.Avatar, "HeroAvatar"),
            MakeHandle("parity.assets#3", assetFile, 3, ClassIDType.Mesh, "HeroMesh"),
            MakeHandle("parity.assets#4", assetFile, 4, ClassIDType.Material, "HeroMat"),
            MakeHandle("parity.assets#5", assetFile, 5, ClassIDType.AnimationClip, "HeroClip")
        };

        Assert.True(cache.SaveIndexCache(gameDir, signature, scan, "2022.3.42f1", handles, preserveSemanticRelations: false));

        using (var conn = cache.CreateConnection(gameDir))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO CompositeAssets (
                    ProjectId, CompositeAssetUniqueID, CompositeKind, DisplayName,
                    RootGameObjectAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                    ControllerAssetUniqueID, SourceFileName, MeshPartCount, DistinctMeshCount,
                    DistinctMaterialCount, Confidence, ResolutionSource
                )
                SELECT Id, 'comp#1', 'container', 'HeroGroup', '', 'parity.assets#1', 'parity.assets#2', '', 'parity.assets', 1, 1, 1, 1, 'test'
                FROM Projects LIMIT 1;

                INSERT INTO CompositeAssetParts (
                    ProjectId, CompositeAssetUniqueID, PartIndex, MeshAssetUniqueID,
                    RendererAssetUniqueID, RendererType, GameObjectAssetUniqueID,
                    GameObjectName, PrimaryMaterialAssetUniqueID, Confidence
                )
                SELECT Id, 'comp#1', 0, 'parity.assets#3', '', 'container', '', '', 'parity.assets#4', 1
                FROM Projects LIMIT 1;

                INSERT INTO AnimationClipTargets (
                    ProjectId, ClipAssetUniqueID, AnimatorAssetUniqueID, AvatarAssetUniqueID,
                    MeshAssetUniqueID, ModelGroupId, RelationKind, MatchScore, MatchedBoneCount, TotalClipBoneCount
                )
                SELECT Id, 'parity.assets#5', 'parity.assets#1', '', '', '', 'container', 5000, 1, 1
                FROM Projects LIMIT 1;

                INSERT INTO MeshMaterials (
                    ProjectId, MeshAssetUniqueID, RendererAssetUniqueID, SubMeshIndex,
                    MaterialSlotIndex, MaterialAssetUniqueID, RendererType, MaterialScore
                )
                SELECT Id, 'parity.assets#3', '', 0, 0, 'parity.assets#4', 'container', 100
                FROM Projects LIMIT 1;
                """;
            cmd.ExecuteNonQuery();
        }

        using (var animatorBrowser = cache.OpenReferenceBrowser(gameDir, signature, "parity.assets#1"))
        {
            var outItems = animatorBrowser.ReadPages().Outgoing.Items;
            var avatarEdge = Assert.Single(outItems, i => i.AssetUniqueId == "parity.assets#2");
            Assert.Equal(AssetReferenceEvidenceKind.Container, avatarEdge.EvidenceKind);
            Assert.Equal(0.01f, avatarEdge.Confidence, 5);

            var partEdge = Assert.Single(outItems, i => i.AssetUniqueId == "parity.assets#3");
            Assert.Equal(AssetReferenceEvidenceKind.Container, partEdge.EvidenceKind);
            Assert.Equal(0.01f, partEdge.Confidence, 5);

            var clipEdge = Assert.Single(animatorBrowser.ReadPages().Incoming.Items, i => i.AssetUniqueId == "parity.assets#5");
            Assert.Equal(AssetReferenceEvidenceKind.Container, clipEdge.EvidenceKind);
            Assert.Equal(0.5f, clipEdge.Confidence, 5);
        }

        using (var meshBrowser = cache.OpenReferenceBrowser(gameDir, signature, "parity.assets#3"))
        {
            var matEdge = Assert.Single(meshBrowser.ReadPages().Outgoing.Items, i => i.AssetUniqueId == "parity.assets#4");
            Assert.Equal(AssetReferenceEvidenceKind.Container, matEdge.EvidenceKind);
        }

        Assert.True(CompactSemanticGraphSidecar.TryLoadOrBuild(cache, gameDir, signature, out var sidecar));
        Assert.NotNull(sidecar);
        Assert.True(sidecar.TryGetNodeId("parity.assets#1", out int animNode));
        Assert.True(sidecar.TryGetNodeId("parity.assets#2", out int avatarNode));
        Assert.True(sidecar.TryGetNodeId("parity.assets#3", out int meshNode));
        Assert.True(sidecar.TryGetNodeId("parity.assets#4", out int matNode));
        Assert.True(sidecar.TryGetNodeId("parity.assets#5", out int clipNode));

        var animOut = sidecar.Graph.GetOutgoingEdgeIds(animNode);
        bool sawAvatarBps = false;
        bool sawMeshBps = false;
        for (int i = 0; i < animOut.Length; i++)
        {
            ref readonly var e = ref sidecar.Graph.GetEdge(animOut[i]);
            if (e.TargetNode == avatarNode)
            {
                Assert.Equal(CompactEvidenceKind.ContainerBinding, e.EvidenceKind);
                Assert.Equal((ushort)100, e.ConfidenceBasisPoints);
                sawAvatarBps = true;
            }
            else if (e.TargetNode == meshNode)
            {
                Assert.Equal(CompactEvidenceKind.ContainerBinding, e.EvidenceKind);
                Assert.Equal((ushort)100, e.ConfidenceBasisPoints);
                sawMeshBps = true;
            }
        }
        Assert.True(sawAvatarBps);
        Assert.True(sawMeshBps);

        var clipOut = sidecar.Graph.GetOutgoingEdgeIds(clipNode);
        bool sawClipContainer = false;
        for (int i = 0; i < clipOut.Length; i++)
        {
            ref readonly var e = ref sidecar.Graph.GetEdge(clipOut[i]);
            if (e.TargetNode == animNode)
            {
                Assert.Equal(CompactEvidenceKind.ContainerBinding, e.EvidenceKind);
                Assert.Equal((ushort)5000, e.ConfidenceBasisPoints);
                sawClipContainer = true;
            }
        }
        Assert.True(sawClipContainer);

        var meshOut = sidecar.Graph.GetOutgoingEdgeIds(meshNode);
        bool sawMeshMatContainer = false;
        for (int i = 0; i < meshOut.Length; i++)
        {
            ref readonly var e = ref sidecar.Graph.GetEdge(meshOut[i]);
            if (e.TargetNode == matNode)
            {
                Assert.Equal(CompactEvidenceKind.ContainerBinding, e.EvidenceKind);
                sawMeshMatContainer = true;
            }
        }
        Assert.True(sawMeshMatContainer);

        var users = cache.FindAssetUniqueIdsUsingTerm(gameDir, signature, "HeroMat");
        Assert.Contains("parity.assets#3", users);
    }

    [Fact]
    public void AssetDependencyGraph_AllPaginatedApis_UnionExactlyWithoutDuplicates()
    {
        using var temp = new TempDir();
        string filePath = Path.Combine(temp.Root, "paged.assets");
        File.WriteAllBytes(filePath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(1, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "mat_1", 0, 0,
                    new[]
                    {
                        ("_MainTex", 0, 10L),
                        ("_SecondTex", 0, 11L),
                        ("_ThirdTex", 0, 12L),
                        ("_MissingTex", 1, 999L)
                    })),
                new SyntheticObj(2, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "mat_2", 0, 0,
                    new[]
                    {
                        ("_MainTex", 0, 10L),
                        ("_SecondTex", 0, 11L),
                        ("_MissingTex2", 1, 998L)
                    })),
                new SyntheticObj(3, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "mat_3", 0, 0,
                    new[]
                    {
                        ("_MainTex", 0, 10L)
                    })),
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_shared_3")),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_shared_2")),
                new SyntheticObj(12, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_single")),
                new SyntheticObj(20, (int)ClassIDType.TextAsset, EncodeTextAsset("orphan_a", "a")),
                new SyntheticObj(21, (int)ClassIDType.TextAsset, EncodeTextAsset("orphan_b", "b")),
                new SyntheticObj(22, (int)ClassIDType.TextAsset, EncodeTextAsset("orphan_c", "c")),
                new SyntheticObj(30, (int)ClassIDType.MeshRenderer, EncodeMinimalMeshRenderer(0, new[] { 1L, 2L })),
                new SyntheticObj(31, (int)ClassIDType.MeshRenderer, EncodeMinimalMeshRenderer(0, new[] { 1L }))
            },
            externals: new[] { "absent.assets" }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(filePath);
        var graph = AssetDependencyGraph.Build(manager.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = temp.Root });
        string scope = graph.GetFileScopeKey(manager.assetsFileList[0]);

        var mat1Key = new ScopedAssetKey(scope, 1);
        var tex10Key = new ScopedAssetKey(scope, 10);

        AssertPagesMatchFull(
            graph.Edges.ToList(),
            page => graph.GetEdgesPage(page),
            e => (e.Source, e.Target, e.RelationLabel, e.ResolutionStatus));

        AssertPagesMatchFull(
            graph.GetDirectDependencies(mat1Key).ToList(),
            page => graph.GetDirectDependenciesPage(mat1Key, page),
            e => (e.Source, e.Target, e.RelationLabel, e.ResolutionStatus));

        AssertPagesMatchFull(
            graph.GetDirectConsumers(tex10Key).ToList(),
            page => graph.GetDirectConsumersPage(tex10Key, page),
            e => (e.Source, e.Target, e.RelationLabel, e.ResolutionStatus));

        AssertPagesMatchFull(
            graph.GetTransitiveDependencies(new ScopedAssetKey(scope, 30)).ToList(),
            page => graph.GetTransitiveDependenciesPage(new ScopedAssetKey(scope, 30), page),
            n => n.Key);

        AssertPagesMatchFull(
            graph.GetTransitiveConsumers(tex10Key).ToList(),
            page => graph.GetTransitiveConsumersPage(tex10Key, page),
            n => n.Key);

        AssertPagesMatchFull(
            graph.GetOrphanNodes().ToList(),
            page => graph.GetOrphanNodesPage(page),
            n => n.Key);

        AssertPagesMatchFull(
            graph.GetSharedResources(minConsumerCount: 2).ToList(),
            page => graph.GetSharedResourcesPage(page, minConsumerCount: 2),
            s => s.Node.Key);

        AssertPagesMatchFull(
            graph.GetBrokenEdges().ToList(),
            page => graph.GetBrokenEdgesPage(page),
            e => (e.Source, e.Target, e.RelationLabel, e.ResolutionStatus));
    }

    [Fact]
    public void AssetDependencyGraph_ExplainReferencePaths_FindsDeterministicDiamondAndCyclePaths()
    {
        using var temp = new TempDir();
        string filePath = Path.Combine(temp.Root, "diamond.assets");
        var tt = BuildMonoBehaviourWithMultiPPtrTypeTree("m_First", "m_Second");

        File.WriteAllBytes(filePath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(1, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithTwoPPtrs("A", 2, 3), tt),
                new SyntheticObj(2, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithTwoPPtrs("B", 4, 3), tt),
                new SyntheticObj(3, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithTwoPPtrs("C", 4, 0), tt),
                new SyntheticObj(4, (int)ClassIDType.MonoBehaviour, EncodeMonoBehaviourWithTwoPPtrs("D", 1, 0), tt)
            }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(filePath);
        var graph = AssetDependencyGraph.Build(manager.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = temp.Root });
        string scope = graph.GetFileScopeKey(manager.assetsFileList[0]);

        var a = new ScopedAssetKey(scope, 1);
        var d = new ScopedAssetKey(scope, 4);
        var paths = graph.ExplainReferencePaths(a, d, includeHeuristic: false, maxPaths: 8, maxDepth: 8);

        Assert.Equal(3, paths.Count);
        var nodeSequences = paths
            .Select(p => string.Join("->", new[] { p.From.PathId }.Concat(p.Edges.Select(e => e.Target!.Value.PathId))))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "1->2->3->4", "1->2->4", "1->3->4" }, nodeSequences);

        foreach (var path in paths)
        {
            var visited = new HashSet<ScopedAssetKey> { path.From };
            foreach (var edge in path.Edges)
            {
                Assert.True(edge.Target.HasValue);
                Assert.True(visited.Add(edge.Target.Value));
            }
        }
    }

    [Fact]
    public void AssetDependencyGraph_LocalizedTargetAndApplyDelta_DoNotReparseUntouchedFiles()
    {
        using var temp = new TempDir();
        string f1Path = Path.Combine(temp.Root, "f1.assets");
        string f2Path = Path.Combine(temp.Root, "f2.assets");
        string f3Path = Path.Combine(temp.Root, "f3.assets");

        File.WriteAllBytes(f1Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(10, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "mat_f1", 0, 0,
                    new[] { ("_MainTex", 1, 100L) }))
            },
            externals: new[] { "f2.assets" }));
        File.WriteAllBytes(f2Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(100, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_v1"))
            }));
        File.WriteAllBytes(f3Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(200, (int)ClassIDType.TextAsset, EncodeTextAsset("untouched", "data"))
            }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(f1Path, f2Path, f3Path);

        var options = new DependencyGraphBuildOptions { BaseDirectory = temp.Root };
        var f1 = manager.assetsFileList.Single(f => f.fileName == "f1.assets");
        var f2 = manager.assetsFileList.Single(f => f.fileName == "f2.assets");
        var f3 = manager.assetsFileList.Single(f => f.fileName == "f3.assets");

        var localized = AssetDependencyGraph.BuildForLocalizedTarget(f1, 10, options, manager.assetsFileList);
        Assert.NotNull(localized);
        Assert.Equal(1, localized.TotalFileParseCount);
        Assert.True(AssetDependencyGraph.TryExtractDirectDependencies(f1, 10, out var directEdges, options, manager.assetsFileList));
        var direct = Assert.Single(directEdges);
        Assert.True(direct.IsProven);
        Assert.Equal(100L, direct.Target!.Value.PathId);

        var fullGraph = AssetDependencyGraph.Build(manager.assetsFileList, options);
        string s1 = fullGraph.GetFileScopeKey(f1);
        string s2 = fullGraph.GetFileScopeKey(f2);
        string s3 = fullGraph.GetFileScopeKey(f3);
        Assert.Equal(1, fullGraph.GetFileParseCount(s1));
        Assert.Equal(1, fullGraph.GetFileParseCount(s2));
        Assert.Equal(1, fullGraph.GetFileParseCount(s3));

        File.WriteAllBytes(f2Path, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(100, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("tex_v2"))
            }));

        using var updatedManager = new AssetsManager { AutoLoadExternalDependencies = false };
        updatedManager.LoadFiles(f2Path);
        fullGraph.ApplyDelta(updatedManager.assetsFileList);

        Assert.Equal(1, fullGraph.GetFileParseCount(s1));
        Assert.Equal(2, fullGraph.GetFileParseCount(s2));
        Assert.Equal(1, fullGraph.GetFileParseCount(s3));
        Assert.True(fullGraph.TryGetNode(new ScopedAssetKey(s2, 100), out var updatedNode));
        Assert.NotNull(updatedNode);
        Assert.Equal("tex_v2", updatedNode.Name);
        var updatedEdge = Assert.Single(fullGraph.GetDirectDependencies(new ScopedAssetKey(s1, 10)));
        Assert.Equal(new ScopedAssetKey(s2, 100), updatedEdge.Target);
    }

    [Fact]
    public void AssetReferencesService_BuildReferencesPage_UncappedTotalAndObjectsVersionInvalidation()
    {
        using var temp = new TempDir();
        string filePath = Path.Combine(temp.Root, "refs.assets");
        File.WriteAllBytes(filePath, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(10, (int)ClassIDType.TextAsset, EncodeTextAsset("alpha", "a")),
                new SyntheticObj(20, (int)ClassIDType.TextAsset, EncodeTextAsset("beta", "b")),
                new SyntheticObj(30, (int)ClassIDType.TextAsset, EncodeTextAsset("gamma", "c"))
            }));

        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(filePath);
        var sf = manager.assetsFileList[0];

        var selected = new AssetItem(new AssetHandle
        {
            UniqueID = "refs.assets#10",
            SerializedFileName = "refs.assets",
            PathID = 10,
            Type = ClassIDType.TextAsset,
            Name = "alpha",
            ByteSize = 16
        });

        var page = AssetReferencesService.BuildReferencesPage(
            selected,
            resolvedObject: null,
            AssetReferenceDirection.References,
            new GraphPageRequest(0, 5),
            new AssetReferencesQueryContext
            {
                MaxItemsPerDirection = 3,
                SemanticCacheLoader = (_, _, outgoing, _) =>
                {
                    for (int i = 0; i < 15; i++)
                    {
                        outgoing.Add(new AssetReferenceItem
                        {
                            AssetUniqueId = $"dep.assets#{i + 1}",
                            Name = $"Dep_{i:D2}",
                            AssetType = ClassIDType.Texture2D,
                            PathId = i + 1,
                            SerializedFileName = "dep.assets",
                            Direction = AssetReferenceDirection.References,
                            Relation = $"_Slot{i}",
                            EvidenceKind = AssetReferenceEvidenceKind.DirectPPtr,
                            ResolutionStatus = AssetReferenceResolutionStatus.Resolved,
                            IsResolved = true,
                            Confidence = 1.0f
                        });
                    }
                }
            });

        Assert.Equal(15, page.TotalCount);
        Assert.Equal(5, page.Items.Count);
        Assert.True(page.HasNext);
        Assert.False(page.HasPrevious);

        Assert.True(sf.TryGetObject(10, out var obj10) && obj10 != null);
        Assert.True(sf.TryGetObject(30, out var obj30) && obj30 != null);
        sf.RemoveObject(obj30);
        Assert.Equal(2, sf.Objects.Count);

        var firstIndex = AssetReferencesService.GetOrBuildCompactIndex(manager.assetsFileList);
        long versionBefore = sf.ObjectsVersion;
        Assert.True(firstIndex.IsValidFor(manager.assetsFileList));

        sf.RemoveObject(obj10);
        sf.AddObject(obj30);

        Assert.Equal(2, sf.Objects.Count);
        Assert.True(sf.ObjectsVersion > versionBefore);
        Assert.False(firstIndex.IsValidFor(manager.assetsFileList));

        var rebuiltIndex = AssetReferencesService.GetOrBuildCompactIndex(manager.assetsFileList);
        Assert.NotSame(firstIndex, rebuiltIndex);
        Assert.True(rebuiltIndex.IsValidFor(manager.assetsFileList));
        Assert.False(rebuiltIndex.TryGetNodeId(sf, 10, out _));
        Assert.True(rebuiltIndex.TryGetNodeId(sf, 30, out _));
    }

    [Fact]
    public void CompactGraphBinaryIndex_RoundTripAndHeaderCorruptionInvalidation()
    {
        using var temp = new TempDir();
        string indexPath = Path.Combine(temp.Root, "graph.ascg");

        var scopeTable = new CompactStringTable(StringComparer.Ordinal);
        int s0 = scopeTable.GetOrAdd("pack_a/file0.assets");
        int s1 = scopeTable.GetOrAdd("pack_b/file1.assets");

        var labelTable = new CompactStringTable(StringComparer.Ordinal);
        int l0 = labelTable.GetOrAdd("_MainTex");
        int l1 = labelTable.GetOrAdd("_BumpMap");
        int l2 = labelTable.GetOrAdd("m_Shader");
        int l3 = labelTable.GetOrAdd("m_Clip");
        int l4 = labelTable.GetOrAdd("m_Mesh");

        var externalTable = new CompactStringTable(StringComparer.OrdinalIgnoreCase);
        externalTable.GetOrAdd("ext_a.assets");
        externalTable.GetOrAdd("ext_b.assets");
        externalTable.GetOrAdd("ext_c.assets");

        var nodeTable = new CompactNodeIdTable();
        int n0 = nodeTable.GetOrAdd(s0, long.MinValue);
        int n1 = nodeTable.GetOrAdd(s0, -1L);
        int n2 = nodeTable.GetOrAdd(s1, 0L);
        int n3 = nodeTable.GetOrAdd(s1, 1024L);

        var builder = new CompactDirectedGraphBuilder(trackPartitions: true);
        builder.AddEdge(new CompactEdgeRecord(n0, n1, l0, CompactEvidenceKind.SerializedPPtr, CompactResolutionStatus.Resolved), partitionId: 0);
        builder.AddEdge(new CompactEdgeRecord(n1, n2, l1, CompactEvidenceKind.HeuristicMatch, CompactResolutionStatus.Resolved, confidenceBasisPoints: 6250), partitionId: 1);
        builder.AddEdge(new CompactEdgeRecord(n2, -1, l2, CompactEvidenceKind.ExternalFileReference, CompactResolutionStatus.Missing, confidenceBasisPoints: 0), partitionId: 1);
        builder.AddAmbiguousEdge(
            new CompactEdgeRecord(n0, -1, l3, CompactEvidenceKind.ExternalFileReference, CompactResolutionStatus.Ambiguous, confidenceBasisPoints: 5000),
            new[] { n2, n3 },
            partitionId: 2);
        builder.AddEdge(new CompactEdgeRecord(n3, n0, l4, CompactEvidenceKind.TypeTreeReference, CompactResolutionStatus.Circular), partitionId: 2);

        var graph = builder.Build(nodeTable.Count);
        var signature = new byte[CompactGraphBinaryIndex.SignatureByteLength];
        for (int i = 0; i < signature.Length; i++)
        {
            signature[i] = (byte)(i * 7 + 3);
        }

        var snapshot = new CompactGraphSnapshot(nodeTable, scopeTable, labelTable, externalTable, graph, flags: 1u << 5);
        CompactGraphBinaryIndex.WriteAtomic(indexPath, signature, snapshot);

        Assert.True(CompactGraphBinaryIndex.TryRead(indexPath, signature, out var loaded));
        Assert.NotNull(loaded);
        Assert.Equal(snapshot.Flags, loaded.Flags);
        Assert.Equal(nodeTable.Count, loaded.NodeTable.Count);
        Assert.Equal(scopeTable.CopyToArray(), loaded.ScopeTable.CopyToArray());
        Assert.Equal(labelTable.CopyToArray(), loaded.LabelTable.CopyToArray());
        Assert.Equal(externalTable.CopyToArray(), loaded.ExternalTable.CopyToArray());
        Assert.Equal(graph.NodeCount, loaded.Graph.NodeCount);
        Assert.Equal(graph.EdgeCount, loaded.Graph.EdgeCount);
        Assert.Equal(graph.AmbiguousGroupCount, loaded.Graph.AmbiguousGroupCount);
        Assert.Equal(graph.AmbiguousNodeCount, loaded.Graph.AmbiguousNodeCount);
        for (int i = 0; i < nodeTable.Count; i++)
        {
            Assert.Equal(nodeTable.GetKey(i), loaded.NodeTable.GetKey(i));
            Assert.Equal(graph.GetOutgoingEdgeIds(i).ToArray(), loaded.Graph.GetOutgoingEdgeIds(i).ToArray());
            Assert.Equal(graph.GetIncomingEdgeIds(i).ToArray(), loaded.Graph.GetIncomingEdgeIds(i).ToArray());
            Assert.Equal(graph.GetAmbiguousIncomingEdgeIds(i).ToArray(), loaded.Graph.GetAmbiguousIncomingEdgeIds(i).ToArray());
        }
        for (int e = 0; e < graph.EdgeCount; e++)
        {
            Assert.Equal(graph.GetEdge(e), loaded.Graph.GetEdge(e));
            Assert.Equal(graph.GetEdgePartition(e), loaded.Graph.GetEdgePartition(e));
        }
        Assert.Equal(graph.GetAmbiguousCandidateNodes(0).ToArray(), loaded.Graph.GetAmbiguousCandidateNodes(0).ToArray());

        var wrongSignature = (byte[])signature.Clone();
        wrongSignature[0] ^= 0xFF;
        Assert.False(CompactGraphBinaryIndex.TryRead(indexPath, wrongSignature, out var badSig));
        Assert.Null(badSig);

        byte[] originalBytes = File.ReadAllBytes(indexPath);

        string flippedFlagPath = Path.Combine(temp.Root, "flipped_flag.ascg");
        byte[] flippedFlag = (byte[])originalBytes.Clone();
        flippedFlag[8] ^= 0x80;
        File.WriteAllBytes(flippedFlagPath, flippedFlag);
        Assert.False(CompactGraphBinaryIndex.TryRead(flippedFlagPath, signature, out var badFlag));
        Assert.Null(badFlag);

        string swappedCountsPath = Path.Combine(temp.Root, "swapped_counts.ascg");
        byte[] swappedCounts = (byte[])originalBytes.Clone();
        for (int b = 0; b < 4; b++)
        {
            (swappedCounts[60 + b], swappedCounts[64 + b]) = (swappedCounts[64 + b], swappedCounts[60 + b]);
        }
        File.WriteAllBytes(swappedCountsPath, swappedCounts);
        Assert.False(CompactGraphBinaryIndex.TryRead(swappedCountsPath, signature, out var badSwap));
        Assert.Null(badSwap);

        string corruptPayloadPath = Path.Combine(temp.Root, "corrupt_payload.ascg");
        byte[] corruptPayload = (byte[])originalBytes.Clone();
        corruptPayload[^1] ^= 0x01;
        File.WriteAllBytes(corruptPayloadPath, corruptPayload);
        Assert.False(CompactGraphBinaryIndex.TryRead(corruptPayloadPath, signature, out var badPayload));
        Assert.Null(badPayload);

        string truncatedPath = Path.Combine(temp.Root, "truncated.ascg");
        File.WriteAllBytes(truncatedPath, originalBytes.AsSpan(0, originalBytes.Length - 10).ToArray());
        Assert.False(CompactGraphBinaryIndex.TryRead(truncatedPath, signature, out var badTrunc));
        Assert.Null(badTrunc);
    }

    [Fact]
    public void CompactSemanticGraphSidecar_RoundTripsAndInvalidatesWhenCommitGenerationAdvances()
    {
        using var root = new SqliteTempDir();
        string gameDir = Directory.CreateDirectory(Path.Combine(root.Path, "Game")).FullName;
        string assetFile = Path.Combine(gameDir, "sidecar.assets");
        File.WriteAllBytes(assetFile, new byte[64]);

        using var cache = new SQLiteProjectIndexCache(Path.Combine(root.Path, "Cache"));
        var scan = ProjectScanner.ScanFolder(gameDir);
        string signature = cache.GetFolderSignature(scan);

        var handles = new List<AssetHandle>
        {
            MakeHandle("sidecar.assets#1", assetFile, 1, ClassIDType.Material, "MatA"),
            MakeHandle("sidecar.assets#2", assetFile, 2, ClassIDType.Texture2D, "TexA"),
            MakeHandle("sidecar.assets#3", assetFile, 3, ClassIDType.Texture2D, "TexB")
        };

        Assert.True(cache.SaveIndexCache(gameDir, signature, scan, "2022.3.42f1", handles, preserveSemanticRelations: false));
        using (var conn = cache.CreateConnection(gameDir))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO AssetEdges (ProjectId, SourceAssetUniqueID, EdgeKind, TargetAssetUniqueID, TargetPathID, IsResolved)
                SELECT Id, 'sidecar.assets#1', 'PPtr', 'sidecar.assets#2', 2, 1 FROM Projects LIMIT 1;
                """;
            cmd.ExecuteNonQuery();
        }

        Assert.True(CompactSemanticGraphSidecar.TryLoadOrBuild(cache, gameDir, signature, out var first));
        Assert.NotNull(first);
        Assert.True(File.Exists(first.SidecarPath));
        Assert.Equal(1, first.EdgeCount);

        Assert.True(CompactSemanticGraphSidecar.TryLoadOrBuild(cache, gameDir, signature, out var cached));
        Assert.NotNull(cached);
        Assert.Equal(first.CommitGeneration, cached.CommitGeneration);
        Assert.Equal(first.SourceSignatureHex, cached.SourceSignatureHex);

        using (var conn = cache.CreateConnection(gameDir))
        using (var tx = conn.BeginTransaction())
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO AssetEdges (ProjectId, SourceAssetUniqueID, EdgeKind, TargetAssetUniqueID, TargetPathID, IsResolved)
                    SELECT Id, 'sidecar.assets#1', 'PPtr', 'sidecar.assets#3', 3, 1 FROM Projects LIMIT 1;
                    """;
                cmd.ExecuteNonQuery();
            }

            SQLiteProjectIndexCache.IncrementCommitGeneration(conn, tx);
            tx.Commit();
        }

        Assert.True(CompactSemanticGraphSidecar.TryLoadOrBuild(cache, gameDir, signature, out var refreshed));
        Assert.NotNull(refreshed);
        Assert.True(refreshed.CommitGeneration > first.CommitGeneration);
        Assert.NotEqual(first.SourceSignatureHex, refreshed.SourceSignatureHex);
        Assert.Equal(2, refreshed.EdgeCount);
    }

    [Fact]
    public void AssetDuplicateDetector_EliminatesUniqueAndDecoyAssets_AndHonorsStructuralExclusion()
    {
        using var temp = new TempDir();

        var uniqueObjects = new SyntheticObj[200];
        long totalDatasetBytes = 0;
        for (int i = 0; i < 200; i++)
        {
            int length = 16_384 + (i * 64);
            byte[] data = EncodeTextAsset($"unique_{i}", BuildPatternString((byte)(i & 0x7F), length));
            uniqueObjects[i] = new SyntheticObj(1000 + i, (int)ClassIDType.TextAsset, data);
            totalDatasetBytes += data.Length;
        }
        File.WriteAllBytes(Path.Combine(temp.Root, "uniques.assets"), BuildSyntheticSerializedFile(uniqueObjects));

        string exactScript = BuildPatternString((byte)'E', 8_192);
        byte[] exactPayload = EncodeTextAsset("exact_copy", exactScript);
        totalDatasetBytes += exactPayload.Length * 3L;
        for (int copy = 0; copy < 3; copy++)
        {
            File.WriteAllBytes(
                Path.Combine(temp.Root, $"exact_{copy}.assets"),
                BuildSyntheticSerializedFile(new[] { new SyntheticObj(10 + copy, (int)ClassIDType.TextAsset, exactPayload) }));
        }

        var decoyA = new StringBuilder(32_768);
        var decoyB = new StringBuilder(32_768);
        for (int i = 0; i < 32_768; i++)
        {
            char ch = (char)('A' + (i % 26));
            decoyA.Append(ch);
            decoyB.Append(i == 16_384 ? 'Z' : ch);
        }
        byte[] decoyPayloadA = EncodeTextAsset("decoy_pair", decoyA.ToString());
        byte[] decoyPayloadB = EncodeTextAsset("decoy_pair", decoyB.ToString());
        totalDatasetBytes += decoyPayloadA.Length + decoyPayloadB.Length;
        File.WriteAllBytes(Path.Combine(temp.Root, "decoy_a.assets"), BuildSyntheticSerializedFile(new[] { new SyntheticObj(201, (int)ClassIDType.TextAsset, decoyPayloadA) }));
        File.WriteAllBytes(Path.Combine(temp.Root, "decoy_b.assets"), BuildSyntheticSerializedFile(new[] { new SyntheticObj(202, (int)ClassIDType.TextAsset, decoyPayloadB) }));

        byte[] structuralPayloadA = EncodeTextAsset("struct_pair", "X" + BuildPatternString((byte)'S', 4_095));
        byte[] structuralPayloadB = EncodeTextAsset("struct_pair", "Y" + BuildPatternString((byte)'S', 4_095));
        totalDatasetBytes += structuralPayloadA.Length + structuralPayloadB.Length;
        File.WriteAllBytes(Path.Combine(temp.Root, "struct_a.assets"), BuildSyntheticSerializedFile(new[] { new SyntheticObj(301, (int)ClassIDType.TextAsset, structuralPayloadA) }));
        File.WriteAllBytes(Path.Combine(temp.Root, "struct_b.assets"), BuildSyntheticSerializedFile(new[] { new SyntheticObj(302, (int)ClassIDType.TextAsset, structuralPayloadB) }));

        var dirReport = AssetDuplicateDetector.DetectFromDirectory(
            temp.Root,
            new DuplicateDetectionOptions
            {
                DetectExactDuplicates = true,
                DetectStructuralDuplicates = true,
                VerifyExactByteEquivalence = true
            });

        Assert.Equal(1, dirReport.ExactDuplicateGroupCount);
        Assert.Equal(3, Assert.Single(dirReport.ExactGroups).MemberCount);
        Assert.Equal(3, dirReport.StructuralDuplicateGroupCount);
        Assert.True(dirReport.EliminatedBySizeCount >= 200);
        Assert.True(dirReport.PayloadBytesRead < totalDatasetBytes / 2,
            $"Expected progressive hashing to read less than half of {totalDatasetBytes} bytes, read {dirReport.PayloadBytesRead}.");
        Assert.True(dirReport.EliminatedByPartialHashCount >= 2);
        Assert.True(dirReport.ExactByteConfirmations > 0);

        using (var manager = new AssetsManager { LazyLoading = true, AutoLoadExternalDependencies = false })
        {
            string[] allFiles = Directory.GetFiles(temp.Root, "*.assets").OrderBy(p => p, StringComparer.Ordinal).ToArray();
            manager.LoadFiles(allFiles);
            var filesReport = AssetDuplicateDetector.DetectFromSerializedFiles(
                manager.assetsFileList,
                baseDirectory: temp.Root,
                new DuplicateDetectionOptions
                {
                    DetectExactDuplicates = true,
                    DetectStructuralDuplicates = true,
                    VerifyExactByteEquivalence = true
                });

            Assert.Equal(dirReport.ExactDuplicateGroupCount, filesReport.ExactDuplicateGroupCount);
            Assert.Equal(dirReport.StructuralDuplicateGroupCount, filesReport.StructuralDuplicateGroupCount);
        }

        var structuralOnlyReport = AssetDuplicateDetector.DetectFromDirectory(
            temp.Root,
            new DuplicateDetectionOptions
            {
                DetectExactDuplicates = false,
                DetectStructuralDuplicates = true,
                ExcludeExactMatchesFromStructuralGroups = true
            });

        Assert.Equal(0, structuralOnlyReport.ExactDuplicateGroupCount);
        Assert.Equal(2, structuralOnlyReport.StructuralDuplicateGroupCount);
        Assert.All(structuralOnlyReport.StructuralGroups, g => Assert.Equal(2, g.MemberCount));
        Assert.All(structuralOnlyReport.StructuralGroups, g => Assert.True(g.HasDifferentContentHashes));
    }

    [Fact]
    public void PortableBuildSnapshot_StreamingRoundTripMatchesSnapshotIdAndFreezesCollections()
    {
        using var temp = new TempDir();
        string buildDir = Directory.CreateDirectory(Path.Combine(temp.Root, "build")).FullName;
        File.WriteAllBytes(Path.Combine(buildDir, "a.assets"), BuildSyntheticSerializedFile(
            new[] { new SyntheticObj(1, (int)ClassIDType.TextAsset, EncodeTextAsset("alpha", "hello")) }));

        var timestamp = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var snapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(
            buildDir,
            new PortableSnapshotOptions
            {
                IncludeContentHashes = true,
                CreatedUtcOverride = timestamp
            });

        Assert.Throws<NotSupportedException>(() => ((IList<PortableSnapshotFileEntry>)snapshot.Files).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<PortableSnapshotAssetEntry>)snapshot.Assets).Clear());

        string jsonText = PortableBuildSnapshotBuilder.ToJson(snapshot);
        var fromString = PortableBuildSnapshotBuilder.FromJson(jsonText);

        string jsonPath = Path.Combine(temp.Root, "snapshot.json");
        PortableBuildSnapshotBuilder.WriteJsonFile(snapshot, jsonPath, indented: false);
        var fromFile = PortableBuildSnapshotBuilder.ReadJsonFile(jsonPath);

        Assert.Equal(snapshot.SnapshotId, fromString.SnapshotId);
        Assert.Equal(snapshot.SnapshotId, fromFile.SnapshotId);
        Assert.Equal(snapshot.Files.Count, fromFile.Files.Count);
        Assert.Equal(snapshot.Assets.Count, fromFile.Assets.Count);
        Assert.Throws<NotSupportedException>(() => ((IList<PortableSnapshotFileEntry>)fromFile.Files).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<PortableSnapshotAssetEntry>)fromFile.Assets).Clear());

        var customSnapshot = PortableBuildSnapshotBuilder.Create(
            new[]
            {
                new PortableSnapshotFileEntry
                {
                    RelativePath = "data.assets",
                    FileSize = 64,
                    FileSha256 = new string('a', 64),
                    UnityVersion = "2022.3.42f1",
                    FormatVersion = 22,
                    ContainerKind = "SerializedFile",
                    ObjectCount = 1
                }
            },
            new[]
            {
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "data.assets",
                    SerializedFileName = "data.assets",
                    PathId = 1,
                    Type = ClassIDType.Texture2D,
                    Name = "tex",
                    ByteSize = 32,
                    StructuralFingerprint = new string('b', 64),
                    ContentHash = new string('c', 64),
                    ExternalResources = new[]
                    {
                        new PortableSnapshotExternalResource
                        {
                            RelativePath = "data.resS",
                            Offset = 0,
                            Size = 16,
                            IntervalHashes = new[]
                            {
                                new PortableSnapshotExternalResourceInterval
                                {
                                    Offset = 0,
                                    Size = 16,
                                    Sha256 = new string('d', 64)
                                }
                            }
                        }
                    }
                }
            },
            includesContentHashes: true,
            createdUtc: timestamp);

        Assert.Throws<NotSupportedException>(() => ((IList<PortableSnapshotExternalResource>)customSnapshot.Assets[0].ExternalResources).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<PortableSnapshotExternalResourceInterval>)customSnapshot.Assets[0].ExternalResources[0].IntervalHashes).Clear());
    }

    [Fact]
    public void PortableBuildSnapshotBuilder_UpdateIncremental_MatchesFreshCreate()
    {
        using var temp = new TempDir();
        string buildDir = Directory.CreateDirectory(Path.Combine(temp.Root, "build")).FullName;
        File.WriteAllBytes(Path.Combine(buildDir, "a.assets"), BuildSyntheticSerializedFile(
            new[] { new SyntheticObj(1, (int)ClassIDType.TextAsset, EncodeTextAsset("a", "one")) }));
        File.WriteAllBytes(Path.Combine(buildDir, "b.assets"), BuildSyntheticSerializedFile(
            new[] { new SyntheticObj(2, (int)ClassIDType.TextAsset, EncodeTextAsset("b", "two")) }));
        File.WriteAllBytes(Path.Combine(buildDir, "c.assets"), BuildSyntheticSerializedFile(
            new[] { new SyntheticObj(3, (int)ClassIDType.TextAsset, EncodeTextAsset("c", "three")) }));

        var options = new PortableSnapshotOptions
        {
            IncludeContentHashes = true,
            CreatedUtcOverride = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)
        };

        var baseline = PortableBuildSnapshotBuilder.CreateFromDirectory(buildDir, options);

        File.WriteAllBytes(Path.Combine(buildDir, "b.assets"), BuildSyntheticSerializedFile(
            new[] { new SyntheticObj(2, (int)ClassIDType.TextAsset, EncodeTextAsset("b", "two_updated")) }));

        var (incremental, stats) = PortableBuildSnapshotBuilder.UpdateIncremental(baseline, buildDir, options);
        var fresh = PortableBuildSnapshotBuilder.CreateFromDirectory(buildDir, options);

        Assert.Equal(2, stats.ReusedFilesCount);
        Assert.Equal(1, stats.RecomputedFilesCount);
        Assert.Equal(0, stats.RemovedFilesCount);
        Assert.Equal(fresh.SnapshotId, incremental.SnapshotId);
    }

    [Fact]
    public void SnapshotBuildComparator_StreamingExcludeUnchanged_MatchesFullCompare()
    {
        var timestamp = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        static PortableSnapshotFileEntry FileEntry(string path, string hash, int count) => new()
        {
            RelativePath = path,
            FileSize = 100,
            FileSha256 = hash,
            UnityVersion = "2022.3.42f1",
            FormatVersion = 22,
            ContainerKind = "SerializedFile",
            ObjectCount = count
        };
        static PortableSnapshotAssetEntry AssetEntry(string file, long pathId, ClassIDType type, string name, string fp, string hash) => new()
        {
            RelativeFilePath = file,
            SerializedFileName = Path.GetFileName(file),
            PathId = pathId,
            Type = type,
            Name = name,
            ByteSize = 64,
            StructuralFingerprint = fp,
            ContentHash = hash
        };

        var baseline = PortableBuildSnapshotBuilder.Create(
            new[]
            {
                FileEntry("keep.assets", new string('1', 64), 3),
                FileEntry("old.assets", new string('2', 64), 2)
            },
            new[]
            {
                AssetEntry("keep.assets", 1, ClassIDType.TextAsset, "UnchangedOne", new string('a', 64), new string('a', 64)),
                AssetEntry("keep.assets", 2, ClassIDType.TextAsset, "ToModify", new string('b', 64), new string('b', 64)),
                AssetEntry("keep.assets", 3, ClassIDType.TextAsset, "OldName", new string('c', 64), new string('c', 64)),
                AssetEntry("old.assets", 4, ClassIDType.TextAsset, "MovedAsset", new string('d', 64), new string('d', 64)),
                AssetEntry("old.assets", 5, ClassIDType.TextAsset, "RemovedAsset", new string('e', 64), new string('e', 64))
            },
            includesContentHashes: true,
            createdUtc: timestamp);

        var target = PortableBuildSnapshotBuilder.Create(
            new[]
            {
                FileEntry("keep.assets", new string('3', 64), 4),
                FileEntry("new.assets", new string('4', 64), 1)
            },
            new[]
            {
                AssetEntry("keep.assets", 1, ClassIDType.TextAsset, "UnchangedOne", new string('a', 64), new string('a', 64)),
                AssetEntry("keep.assets", 2, ClassIDType.TextAsset, "ToModify", new string('f', 64), new string('9', 64)),
                AssetEntry("keep.assets", 3, ClassIDType.TextAsset, "NewName", new string('c', 64), new string('c', 64)),
                AssetEntry("new.assets", 4, ClassIDType.TextAsset, "MovedAsset", new string('d', 64), new string('d', 64)),
                AssetEntry("keep.assets", 6, ClassIDType.TextAsset, "AddedAsset", new string('8', 64), new string('8', 64))
            },
            includesContentHashes: true,
            createdUtc: timestamp);

        var full = SnapshotBuildComparator.Compare(baseline, target);
        var streamed = new List<SnapshotAssetDiffEntry>();
        var filtered = SnapshotBuildComparator.Compare(
            baseline,
            target,
            new SnapshotComparisonOptions
            {
                IncludeUnchanged = false,
                OnAssetDiff = streamed.Add
            });

        var expectedChanges = full.AssetDiffs
            .Where(d => d.ChangeKind is not (SnapshotAssetChangeKind.UnchangedContentVerified or SnapshotAssetChangeKind.UnchangedMetadataOnly))
            .ToList();

        Assert.Equal(expectedChanges.Count, streamed.Count);
        Assert.Equal(expectedChanges.Count, filtered.AssetDiffs.Count);
        Assert.Equal(full.UnchangedCount, filtered.UnchangedCount);
        Assert.Equal(full.ModifiedCount, filtered.ModifiedCount);
        Assert.Equal(full.AddedCount, filtered.AddedCount);
        Assert.Equal(full.RemovedCount, filtered.RemovedCount);
        Assert.Equal(full.RenamedCount, filtered.RenamedCount);
        Assert.Equal(full.MovedCount, filtered.MovedCount);

        for (int i = 0; i < expectedChanges.Count; i++)
        {
            Assert.Equal(expectedChanges[i].ChangeKind, streamed[i].ChangeKind);
            Assert.Equal(expectedChanges[i].BaselineAsset?.PathId, streamed[i].BaselineAsset?.PathId);
            Assert.Equal(expectedChanges[i].TargetAsset?.PathId, streamed[i].TargetAsset?.PathId);
            Assert.Equal(expectedChanges[i].BaselineAsset?.RelativeFilePath, streamed[i].BaselineAsset?.RelativeFilePath);
            Assert.Equal(expectedChanges[i].TargetAsset?.RelativeFilePath, streamed[i].TargetAsset?.RelativeFilePath);
        }
    }

    [Fact]
    public void BuildDiffContentVerifier_SelectiveRequestedPathIdsAndLruEviction_RemainAccurate()
    {
        using var temp = new TempDir();
        string baseDir = Directory.CreateDirectory(Path.Combine(temp.Root, "base")).FullName;
        string targetDir = Directory.CreateDirectory(Path.Combine(temp.Root, "target")).FullName;

        var basePaths = new string[3];
        var targetPaths = new string[3];
        for (int i = 0; i < 3; i++)
        {
            string fileName = $"c{i}.assets";
            basePaths[i] = Path.Combine(baseDir, fileName);
            targetPaths[i] = Path.Combine(targetDir, fileName);
            File.WriteAllBytes(basePaths[i], BuildSyntheticSerializedFile(
                new[]
                {
                    new SyntheticObj(1, (int)ClassIDType.TextAsset, EncodeTextAsset("same", $"same_{i}")),
                    new SyntheticObj(2, (int)ClassIDType.TextAsset, EncodeTextAsset("diff", $"before_{i}"))
                }));
            File.WriteAllBytes(targetPaths[i], BuildSyntheticSerializedFile(
                new[]
                {
                    new SyntheticObj(1, (int)ClassIDType.TextAsset, EncodeTextAsset("same", $"same_{i}")),
                    new SyntheticObj(2, (int)ClassIDType.TextAsset, EncodeTextAsset("diff", $"after_{i}"))
                }));
        }

        var verifier = new BuildDiffContentVerifier(caseSensitivePaths: false, maxCachedContainers: 2);
        for (int i = 0; i < 3; i++)
        {
            string name = $"c{i}.assets";
            verifier.RequestObject(basePaths[i], name, 1);
            verifier.RequestObject(basePaths[i], name, 2);
            verifier.RequestObject(targetPaths[i], name, 1);
            verifier.RequestObject(targetPaths[i], name, 2);
        }

        static BuildDiffAssetSnapshot Snap(string fileName, string path, long pathId, string name) =>
            new($"{fileName}#{pathId}", fileName, path, pathId, name, ClassIDType.TextAsset, string.Empty, 0, 0);

        Assert.Equal(
            BuildDiffContentVerdict.Identical,
            verifier.Compare(Snap("c0.assets", basePaths[0], 1, "same"), Snap("c0.assets", targetPaths[0], 1, "same"), CancellationToken.None, out _));
        int opensAfterFirstPair = verifier.ContainersOpened;
        Assert.Equal(2, opensAfterFirstPair);

        Assert.Equal(
            BuildDiffContentVerdict.Different,
            verifier.Compare(Snap("c0.assets", basePaths[0], 2, "diff"), Snap("c0.assets", targetPaths[0], 2, "diff"), CancellationToken.None, out _));
        Assert.Equal(opensAfterFirstPair, verifier.ContainersOpened);

        Assert.Equal(
            BuildDiffContentVerdict.Identical,
            verifier.Compare(Snap("c1.assets", basePaths[1], 1, "same"), Snap("c1.assets", targetPaths[1], 1, "same"), CancellationToken.None, out _));
        Assert.Equal(
            BuildDiffContentVerdict.Different,
            verifier.Compare(Snap("c2.assets", basePaths[2], 2, "diff"), Snap("c2.assets", targetPaths[2], 2, "diff"), CancellationToken.None, out _));

        Assert.Equal(
            BuildDiffContentVerdict.Different,
            verifier.Compare(Snap("c0.assets", basePaths[0], 2, "diff"), Snap("c0.assets", targetPaths[0], 2, "diff"), CancellationToken.None, out _));
        Assert.True(verifier.ContainersOpened > opensAfterFirstPair);
    }

    [Fact]
    public void AssetSemanticDiffService_DiffReferenceGraphsAndDiffText_ProduceExactDeltasAndHunks()
    {
        using var temp = new TempDir();
        string baseDir = Directory.CreateDirectory(Path.Combine(temp.Root, "v1")).FullName;
        string targetDir = Directory.CreateDirectory(Path.Combine(temp.Root, "v2")).FullName;
        string baseFile = Path.Combine(baseDir, "scene.assets");
        string targetFile = Path.Combine(targetDir, "scene.assets");

        File.WriteAllBytes(baseFile, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(1, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "mat", 0, 0,
                    new[]
                    {
                        ("_KeepTex", 0, 10L),
                        ("_RemoveTex", 0, 11L),
                        ("_MainTex", 0, 12L)
                    })),
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("keep")),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("removed")),
                new SyntheticObj(12, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("old_main")),
                new SyntheticObj(13, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("new_main")),
                new SyntheticObj(14, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("added"))
            }));

        File.WriteAllBytes(targetFile, BuildSyntheticSerializedFile(
            new[]
            {
                new SyntheticObj(1, (int)ClassIDType.Material, EncodeMinimalMaterial(
                    "mat", 0, 0,
                    new[]
                    {
                        ("_KeepTex", 0, 10L),
                        ("_AddTex", 0, 14L),
                        ("_MainTex", 0, 13L)
                    })),
                new SyntheticObj(10, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("keep")),
                new SyntheticObj(11, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("removed")),
                new SyntheticObj(12, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("old_main")),
                new SyntheticObj(13, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("new_main")),
                new SyntheticObj(14, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("added"))
            }));

        using var baseMgr = new AssetsManager { AutoLoadExternalDependencies = false };
        using var targetMgr = new AssetsManager { AutoLoadExternalDependencies = false };
        baseMgr.LoadFiles(baseFile);
        targetMgr.LoadFiles(targetFile);

        var baseGraph = AssetDependencyGraph.Build(baseMgr.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = baseDir });
        var targetGraph = AssetDependencyGraph.Build(targetMgr.assetsFileList, new DependencyGraphBuildOptions { BaseDirectory = targetDir });

        var graphDiff = AssetSemanticDiffService.DiffReferenceGraphs(baseGraph, targetGraph);
        Assert.True(graphDiff.HasChanges);
        Assert.Equal(1, graphDiff.AddedEdgeCount);
        Assert.Equal(1, graphDiff.RemovedEdgeCount);
        Assert.Equal(1, graphDiff.RetargetedEdgeCount);
        Assert.Contains(graphDiff.OutgoingDeltas, d => d.ChangeKind == ReferenceDeltaKind.Added && d.RelationLabel == "_AddTex");
        Assert.Contains(graphDiff.OutgoingDeltas, d => d.ChangeKind == ReferenceDeltaKind.Removed && d.RelationLabel == "_RemoveTex");
        Assert.Contains(graphDiff.OutgoingDeltas, d => d.ChangeKind == ReferenceDeltaKind.Retargeted && d.RelationLabel == "_MainTex");

        var lineEndingOnly = AssetSemanticDiffService.DiffText("line1\r\nline2\r\n", "line1\nline2\n");
        Assert.False(lineEndingOnly.HasChanges);
        Assert.Equal(0, lineEndingOnly.AddedLines);
        Assert.Equal(0, lineEndingOnly.RemovedLines);

        var modifiedText = AssetSemanticDiffService.DiffText(
            "header\r\nold_value\r\nfooter\r\n",
            "header\nnew_value\nextra\nfooter\n",
            "before.txt",
            "after.txt");
        Assert.True(modifiedText.HasChanges);
        Assert.Equal(2, modifiedText.AddedLines);
        Assert.Equal(1, modifiedText.RemovedLines);
        Assert.NotEmpty(modifiedText.Hunks);
        string unified = modifiedText.FormatUnifiedDiff();
        Assert.Contains("-old_value", unified);
        Assert.Contains("+new_value", unified);
        Assert.Contains("+extra", unified);
    }

    private static void AssertPagesMatchFull<T, TKey>(
        IReadOnlyList<T> expected,
        Func<GraphPageRequest, GraphPageResult<T>> getPage,
        Func<T, TKey> keySelector)
    {
        const int pageSize = 2;
        var collected = new List<T>();
        var seen = new HashSet<TKey>();
        int offset = 0;

        while (true)
        {
            var page = getPage(new GraphPageRequest(offset, pageSize));
            Assert.Equal(expected.Count, page.TotalCount);
            Assert.Equal(offset > 0, page.HasPrevious);
            foreach (var item in page.Items)
            {
                Assert.True(seen.Add(keySelector(item)));
                collected.Add(item);
            }

            if (!page.HasNext)
            {
                break;
            }

            offset += pageSize;
        }

        Assert.Equal(expected.Count, collected.Count);
        Assert.Equal(expected.Select(keySelector).ToHashSet(), seen);

        var pastEnd = getPage(new GraphPageRequest(expected.Count + 10, pageSize));
        Assert.Empty(pastEnd.Items);
        Assert.Equal(expected.Count, pastEnd.TotalCount);
        Assert.True(pastEnd.HasPrevious);
        Assert.False(pastEnd.HasNext);

        var zeroLimit = getPage(new GraphPageRequest(0, 0));
        Assert.Empty(zeroLimit.Items);
        Assert.Equal(expected.Count, zeroLimit.TotalCount);
    }

    private static AssetHandle MakeHandle(string uid, string filePath, long pathId, ClassIDType type, string name) => new()
    {
        UniqueID = uid,
        SerializedFileName = Path.GetFileName(filePath),
        OriginalPath = filePath,
        PathID = pathId,
        Type = type,
        Name = name,
        ByteSize = 32
    };

    private static string BuildPatternString(byte seed, int length)
    {
        char ch = seed is >= 32 and <= 126 ? (char)seed : (char)('a' + (seed % 26));
        return new string(ch, length);
    }

    private readonly record struct SyntheticObj(
        long PathId,
        int ClassId,
        byte[] Payload,
        IReadOnlyList<SyntheticTypeTreeNode>? TypeTree = null);

    private readonly record struct SyntheticTypeTreeNode(
        int Level,
        string Type,
        string Name,
        int ByteSize,
        byte TypeFlags,
        int MetaFlag);

    private static byte[] BuildSyntheticSerializedFile(
        IReadOnlyList<SyntheticObj> objects,
        IReadOnlyList<string>? externals = null)
    {
        const int headerSize = 48;
        bool hasAnyTypeTree = objects.Any(static o => o.TypeTree is { Count: > 0 });

        var typeSpecs = new List<(int ClassId, IReadOnlyList<SyntheticTypeTreeNode>? Tree)>();
        var objTypeIndices = new int[objects.Count];

        for (int i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            int existingIdx = -1;
            for (int t = 0; t < typeSpecs.Count; t++)
            {
                if (typeSpecs[t].ClassId == obj.ClassId && ReferenceEquals(typeSpecs[t].Tree, obj.TypeTree))
                {
                    existingIdx = t;
                    break;
                }
            }

            if (existingIdx < 0)
            {
                existingIdx = typeSpecs.Count;
                typeSpecs.Add((obj.ClassId, obj.TypeTree));
            }

            objTypeIndices[i] = existingIdx;
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8);

        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes("2022.3.42f1\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(hasAnyTypeTree);

        bw.Write(typeSpecs.Count);
        for (int t = 0; t < typeSpecs.Count; t++)
        {
            var (classId, tree) = typeSpecs[t];
            bw.Write(classId);
            bw.Write(false);
            bw.Write((short)-1);
            if (classId == (int)ClassIDType.MonoBehaviour)
            {
                bw.Write(new byte[16]);
            }
            bw.Write(new byte[16]);

            if (hasAnyTypeTree)
            {
                WriteTypeTreeBlob(bw, tree ?? Array.Empty<SyntheticTypeTreeNode>());
                bw.Write(0);
            }
        }

        bw.Write(objects.Count);
        long dataStart = 0;
        for (int i = 0; i < objects.Count; i++)
        {
            Align4(bw, ms);
            bw.Write(objects[i].PathId);
            bw.Write(dataStart);
            bw.Write((uint)objects[i].Payload.Length);
            bw.Write(objTypeIndices[i]);
            dataStart += (objects[i].Payload.Length + 7) & ~7;
        }

        bw.Write(0);

        int extCount = externals?.Count ?? 0;
        bw.Write(extCount);
        for (int e = 0; e < extCount; e++)
        {
            bw.Write((byte)0);
            bw.Write(new byte[16]);
            bw.Write(0);
            bw.Write(Encoding.UTF8.GetBytes(externals![e]));
            bw.Write((byte)0);
        }

        bw.Write(0);
        bw.Write((byte)0);

        uint metadataSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0)
        {
            bw.Write((byte)0);
        }

        long dataOffset = ms.Position;
        for (int i = 0; i < objects.Count; i++)
        {
            bw.Write(objects[i].Payload);
            while ((ms.Position - dataOffset) % 8 != 0)
            {
                bw.Write((byte)0);
            }
        }

        bw.Flush();
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), (uint)SerializedFileFormatVersion.LargeFilesSupport);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static void WriteTypeTreeBlob(BinaryWriter bw, IReadOnlyList<SyntheticTypeTreeNode> nodes)
    {
        var strBuf = new MemoryStream();
        var strOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);

        uint InternString(string value)
        {
            if (strOffsets.TryGetValue(value, out uint existing))
            {
                return existing;
            }

            uint offset = (uint)strBuf.Position;
            var raw = Encoding.UTF8.GetBytes(value);
            strBuf.Write(raw, 0, raw.Length);
            strBuf.WriteByte(0);
            strOffsets[value] = offset;
            return offset;
        }

        var encodedNodes = new (SyntheticTypeTreeNode Node, uint TypeOff, uint NameOff)[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            encodedNodes[i] = (nodes[i], InternString(nodes[i].Type), InternString(nodes[i].Name));
        }

        var strBytes = strBuf.ToArray();
        bw.Write(nodes.Count);
        bw.Write(strBytes.Length);

        for (int i = 0; i < encodedNodes.Length; i++)
        {
            var (node, typeOff, nameOff) = encodedNodes[i];
            bw.Write((ushort)1);
            bw.Write((byte)node.Level);
            bw.Write(node.TypeFlags);
            bw.Write(typeOff);
            bw.Write(nameOff);
            bw.Write(node.ByteSize);
            bw.Write(i);
            bw.Write(node.MetaFlag);
            bw.Write(0UL);
        }

        bw.Write(strBytes);
    }

    private static byte[] EncodeTextAsset(string name, string content)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteAlignedString(bw, ms, name);
        WriteAlignedString(bw, ms, content);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalTexture2D(string name)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteAlignedString(bw, ms, name);
        bw.Write(0);
        bw.Write(false);
        bw.Write(false);
        Align4(bw, ms);
        bw.Write(2);
        bw.Write(2);
        bw.Write(16);
        bw.Write(0);
        bw.Write((int)TextureFormat.RGBA32);
        bw.Write(1);
        bw.Write(false);
        bw.Write(false);
        bw.Write(false);
        Align4(bw, ms);
        WriteAlignedString(bw, ms, string.Empty);
        bw.Write(false);
        Align4(bw, ms);
        bw.Write(0);
        bw.Write(1);
        bw.Write(2);
        bw.Write(0);
        bw.Write(1);
        bw.Write(0f);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(1);
        bw.Write(0);
        bw.Write(16);
        bw.Write(new byte[16]);
        bw.Write(0UL);
        bw.Write(0U);
        WriteAlignedString(bw, ms, string.Empty);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalMaterial(
        string name,
        int shaderFileId,
        long shaderPathId,
        IReadOnlyList<(string Key, int FileId, long PathId)> texEnvs)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteAlignedString(bw, ms, name);
        WritePPtr(bw, shaderFileId, shaderPathId);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0U);
        bw.Write(false);
        bw.Write(false);
        Align4(bw, ms);
        bw.Write(2000);
        bw.Write(0);
        bw.Write(0);
        bw.Write(texEnvs.Count);
        for (int i = 0; i < texEnvs.Count; i++)
        {
            WriteAlignedString(bw, ms, texEnvs[i].Key);
            WritePPtr(bw, texEnvs[i].FileId, texEnvs[i].PathId);
            bw.Write(1f);
            bw.Write(1f);
            bw.Write(0f);
            bw.Write(0f);
        }
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Write(0);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeGameObject(string name, IReadOnlyList<long> componentPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(componentPathIds.Count);
        for (int i = 0; i < componentPathIds.Count; i++)
        {
            WritePPtr(bw, 0, componentPathIds[i]);
        }
        bw.Write(0);
        WriteAlignedString(bw, ms, name);
        bw.Write((ushort)0);
        bw.Write(true);
        Align4(bw, ms);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeTransform(long gameObjectPathId, IReadOnlyList<long> childrenPathIds, long fatherPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, gameObjectPathId);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(1f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(1f);
        bw.Write(1f);
        bw.Write(1f);
        bw.Write(childrenPathIds.Count);
        for (int i = 0; i < childrenPathIds.Count; i++)
        {
            WritePPtr(bw, 0, childrenPathIds[i]);
        }
        WritePPtr(bw, 0, fatherPathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalMeshRenderer(long gameObjectPathId, IReadOnlyList<long> materialPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, gameObjectPathId);
        bw.Write(true);
        bw.Write((byte)1);
        bw.Write((byte)1);
        bw.Write((byte)1);
        bw.Write((byte)0);
        bw.Write((byte)1);
        bw.Write((byte)1);
        bw.Write((byte)1);
        bw.Write((byte)0);
        bw.Write((byte)0);
        Align4(bw, ms);
        bw.Write(1U);
        bw.Write(0);
        bw.Write((ushort)0xFFFF);
        bw.Write((ushort)0xFFFF);
        bw.Write(1f);
        bw.Write(1f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(1f);
        bw.Write(1f);
        bw.Write(0f);
        bw.Write(0f);
        bw.Write(materialPathIds.Count);
        for (int i = 0; i < materialPathIds.Count; i++)
        {
            WritePPtr(bw, 0, materialPathIds[i]);
        }
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        WritePPtr(bw, 0, 0);
        WritePPtr(bw, 0, 0);
        WritePPtr(bw, 0, 0);
        bw.Write(0U);
        bw.Write((short)0);
        bw.Write((short)0);
        WritePPtr(bw, 0, 0);
        WritePPtr(bw, 0, 0);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMonoBehaviourWithSinglePPtr(string name, int targetFileId, long targetPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, 0);
        bw.Write((byte)1);
        Align4(bw, ms);
        WritePPtr(bw, 0, 0);
        WriteAlignedString(bw, ms, name);
        WritePPtr(bw, targetFileId, targetPathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMonoBehaviourWithTwoPPtrs(string name, long firstPathId, long secondPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WritePPtr(bw, 0, 0);
        bw.Write((byte)1);
        Align4(bw, ms);
        WritePPtr(bw, 0, 0);
        WriteAlignedString(bw, ms, name);
        WritePPtr(bw, 0, firstPathId);
        WritePPtr(bw, 0, secondPathId);
        bw.Flush();
        return ms.ToArray();
    }

    private static IReadOnlyList<SyntheticTypeTreeNode> BuildMonoBehaviourWithPPtrTypeTree(string fieldName, string pptrType)
    {
        return new[]
        {
            new SyntheticTypeTreeNode(0, "MonoBehaviour", "Base", -1, 0, 0),
            new SyntheticTypeTreeNode(1, "PPtr<GameObject>", "m_GameObject", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "UInt8", "m_Enabled", 1, 0, 0x4000),
            new SyntheticTypeTreeNode(1, "PPtr<MonoScript>", "m_Script", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "string", "m_Name", -1, 0, 0x4000),
            new SyntheticTypeTreeNode(2, "Array", "Array", -1, 1, 0x4000),
            new SyntheticTypeTreeNode(3, "int", "size", 4, 0, 0),
            new SyntheticTypeTreeNode(3, "char", "data", 1, 0, 0),
            new SyntheticTypeTreeNode(1, pptrType, fieldName, 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0)
        };
    }

    private static IReadOnlyList<SyntheticTypeTreeNode> BuildMonoBehaviourWithMultiPPtrTypeTree(string firstField, string secondField)
    {
        return new[]
        {
            new SyntheticTypeTreeNode(0, "MonoBehaviour", "Base", -1, 0, 0),
            new SyntheticTypeTreeNode(1, "PPtr<GameObject>", "m_GameObject", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "UInt8", "m_Enabled", 1, 0, 0x4000),
            new SyntheticTypeTreeNode(1, "PPtr<MonoScript>", "m_Script", 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "string", "m_Name", -1, 0, 0x4000),
            new SyntheticTypeTreeNode(2, "Array", "Array", -1, 1, 0x4000),
            new SyntheticTypeTreeNode(3, "int", "size", 4, 0, 0),
            new SyntheticTypeTreeNode(3, "char", "data", 1, 0, 0),
            new SyntheticTypeTreeNode(1, "PPtr<$MonoBehaviour>", firstField, 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0),
            new SyntheticTypeTreeNode(1, "PPtr<$MonoBehaviour>", secondField, 12, 0, 0),
            new SyntheticTypeTreeNode(2, "int", "m_FileID", 4, 0, 0),
            new SyntheticTypeTreeNode(2, "SInt64", "m_PathID", 8, 0, 0)
        };
    }

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
    {
        bw.Write(fileId);
        bw.Write(pathId);
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string value)
    {
        var raw = Encoding.UTF8.GetBytes(value);
        bw.Write(raw.Length);
        bw.Write(raw);
        Align4(bw, ms);
    }

    private static void Align4(BinaryWriter bw, MemoryStream ms)
    {
        while (ms.Position % 4 != 0)
        {
            bw.Write((byte)0);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; }

        public TempDir()
        {
            Root = Path.Combine(Path.GetTempPath(), "AssetStudio_GraphDiffTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class SqliteTempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("AssetStudio_GraphSqliteTests_").FullName;

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
