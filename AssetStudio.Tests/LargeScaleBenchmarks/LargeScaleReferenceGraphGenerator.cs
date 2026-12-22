#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.Indexing;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public sealed class GeneratedReferenceGraphSummary
    {
        public string RootDirectory { get; init; } = string.Empty;
        public List<string> GeneratedFiles { get; } = new();
        public int DeepChainDepth { get; set; }
        public long DeepChainHeadPathId { get; set; }
        public long DeepChainTailPathId { get; set; }
        public int CycleCount { get; set; }
        public int SharedHubCount { get; set; }
        public int SharedConsumerCount { get; set; }
        public int OrphanCount { get; set; }
        public int BrokenReferenceCount { get; set; }
        public int ExternalReferenceCount { get; set; }
        public int DenseNodeCount { get; set; }
        public int DenseOutDegree { get; set; }
        public int SparseNodeCount { get; set; }
        public int ReusedSubgraphRootCount { get; set; }
        public long ReusedSubgraphSharedLeafPathId { get; set; }
        public long TotalObjectCount { get; set; }
        public string PrimaryFileName { get; set; } = string.Empty;
        public string ExternalTargetFileName { get; set; } = string.Empty;
    }

    public static class LargeScaleReferenceGraphGenerator
    {
        public const int DefaultRelationBatchSize = 50_000;

        public static GeneratedReferenceGraphSummary GenerateTopology(
            string directory,
            ReferenceGraphTopology topology,
            int baseNodeCount,
            ulong seed,
            string unityVersion = "2022.3.20f1",
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
            Directory.CreateDirectory(directory);

            int size = Math.Max(8, baseNodeCount);
            var summary = new GeneratedReferenceGraphSummary { RootDirectory = directory };
            var rng = new DeterministicPrng(seed);

            switch (topology)
            {
                case ReferenceGraphTopology.DeepChains:
                    WriteDeepChainTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.CircularDependencies:
                    WriteCircularTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.SharedDependencies:
                    WriteSharedTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.OrphanObjects:
                    WriteOrphanTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.BrokenReferences:
                    WriteBrokenTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.ExternalReferences:
                    WriteExternalTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.DenseGraphs:
                    WriteDenseTopology(directory, size, ref rng, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.SparseGraphs:
                    WriteSparseTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.HighlyReusedSubgraphs:
                    WriteReusedSubgraphTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                case ReferenceGraphTopology.MillionsOfRelations:
                    WriteSparseTopology(directory, size, unityVersion, summary, cancellationToken);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(topology), topology, "Unsupported reference graph topology.");
            }

            return summary;
        }

        public static GeneratedReferenceGraphSummary GenerateCombinedGraphDataset(
            string directory,
            int baseNodeCount = 64,
            ulong seed = 0x51A7_E5ED_0001_2026UL,
            string unityVersion = "2022.3.20f1",
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
            Directory.CreateDirectory(directory);

            int size = Math.Max(32, baseNodeCount);
            int chainDepth = Math.Max(200, size * 4);
            int sharedConsumers = Math.Max(24, size / 2);
            int denseNodes = Math.Clamp(size / 2, 20, 64);
            int denseOutDegree = Math.Min(16, denseNodes - 1);
            int reusedRoots = Math.Max(32, size);
            int orphanCount = Math.Max(12, size / 4);
            int sparseNodes = Math.Max(16, size / 2);

            const string primaryFileName = "combined_graph.assets";
            const string externalFileName = "combined_external.assets";

            string externalPath = Path.Combine(directory, externalFileName);
            var externalObjects = new List<SyntheticObjectDescriptor>(16);
            for (int i = 0; i < 16; i++)
            {
                externalObjects.Add(new SyntheticObjectDescriptor(
                    PathId: 50_000L + i,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"ExternalTarget_{i:D3}")));
            }

            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                externalPath,
                externalObjects,
                includeAssetBundleManifest: false,
                unityVersion: unityVersion,
                seed: seed ^ 0x1001UL,
                cancellationToken: cancellationToken);

            var objects = new List<SyntheticObjectDescriptor>();
            long nextId = 1L;
            var summary = new GeneratedReferenceGraphSummary
            {
                RootDirectory = directory,
                PrimaryFileName = primaryFileName,
                ExternalTargetFileName = externalFileName
            };
            summary.GeneratedFiles.Add(externalPath);

            long chainStart = nextId;
            for (int i = 0; i <= chainDepth; i++)
            {
                long pathId = nextId++;
                (int FileId, long PathId)[]? refs = i < chainDepth
                    ? new[] { (0, pathId + 1L) }
                    : null;
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: pathId,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"Chain_{i:D4}"),
                    ExternalRefs: refs));
            }

            summary.DeepChainDepth = chainDepth;
            summary.DeepChainHeadPathId = chainStart;
            summary.DeepChainTailPathId = chainStart + chainDepth;

            long selfLoopId = nextId++;
            objects.Add(new SyntheticObjectDescriptor(
                PathId: selfLoopId,
                Kind: SyntheticAssetKind.Shader,
                Name: "CycleSelf",
                ExternalRefs: new[] { (0, selfLoopId) }));

            long cycle2A = nextId++;
            long cycle2B = nextId++;
            objects.Add(new SyntheticObjectDescriptor(cycle2A, SyntheticAssetKind.Shader, "Cycle2_A", ExternalRefs: new[] { (0, cycle2B) }));
            objects.Add(new SyntheticObjectDescriptor(cycle2B, SyntheticAssetKind.Shader, "Cycle2_B", ExternalRefs: new[] { (0, cycle2A) }));

            long cycle3A = nextId++;
            long cycle3B = nextId++;
            long cycle3C = nextId++;
            objects.Add(new SyntheticObjectDescriptor(cycle3A, SyntheticAssetKind.Shader, "Cycle3_A", ExternalRefs: new[] { (0, cycle3B) }));
            objects.Add(new SyntheticObjectDescriptor(cycle3B, SyntheticAssetKind.Shader, "Cycle3_B", ExternalRefs: new[] { (0, cycle3C) }));
            objects.Add(new SyntheticObjectDescriptor(cycle3C, SyntheticAssetKind.Shader, "Cycle3_C", ExternalRefs: new[] { (0, cycle3A) }));

            const int longCycleLen = 8;
            long longCycleBase = nextId;
            for (int i = 0; i < longCycleLen; i++)
            {
                long cur = nextId++;
                long target = longCycleBase + ((i + 1) % longCycleLen);
                objects.Add(new SyntheticObjectDescriptor(cur, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"CycleLong_{i:D2}"), ExternalRefs: new[] { (0, target) }));
            }

            summary.CycleCount = 4;

            long hubA = nextId++;
            long hubB = nextId++;
            objects.Add(new SyntheticObjectDescriptor(hubA, SyntheticAssetKind.Shader, "SharedHub_A"));
            objects.Add(new SyntheticObjectDescriptor(hubB, SyntheticAssetKind.Shader, "SharedHub_B"));
            for (int i = 0; i < sharedConsumers; i++)
            {
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: nextId++,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"SharedConsumer_{i:D3}"),
                    ExternalRefs: new[] { (0, hubA), (0, hubB) }));
            }

            summary.SharedHubCount = 2;
            summary.SharedConsumerCount = sharedConsumers;

            for (int i = 0; i < orphanCount; i++)
            {
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: nextId++,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"Orphan_{i:D3}")));
            }

            summary.OrphanCount = orphanCount;

            for (int i = 0; i < 6; i++)
            {
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: nextId++,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"BrokenIntra_{i:D2}"),
                    ExternalRefs: new[] { (0, 999_900_000L + i) }));
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: nextId++,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"BrokenExt_{i:D2}"),
                    ExternalRefs: new[] { (99, 100L + i) }));
            }

            summary.BrokenReferenceCount = 12;

            for (int i = 0; i < externalObjects.Count; i++)
            {
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: nextId++,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"ExternalConsumer_{i:D2}"),
                    ExternalRefs: new[] { (1, externalObjects[i].PathId) }));
            }

            summary.ExternalReferenceCount = externalObjects.Count;

            long denseBase = nextId;
            for (int i = 0; i < denseNodes; i++)
            {
                long cur = nextId++;
                var refs = new (int FileId, long PathId)[denseOutDegree];
                for (int e = 0; e < denseOutDegree; e++)
                {
                    int targetOffset = (i + 1 + e) % denseNodes;
                    if (targetOffset == i)
                    {
                        targetOffset = (targetOffset + 1) % denseNodes;
                    }

                    refs[e] = (0, denseBase + targetOffset);
                }

                objects.Add(new SyntheticObjectDescriptor(
                    PathId: cur,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"Dense_{i:D3}"),
                    ExternalRefs: refs));
            }

            summary.DenseNodeCount = denseNodes;
            summary.DenseOutDegree = denseOutDegree;

            long sparseBase = nextId;
            for (int i = 0; i < sparseNodes; i++)
            {
                long cur = nextId++;
                int parentIdx = (i - 1) / 2;
                (int FileId, long PathId)[]? refs = i > 0
                    ? new[] { (0, sparseBase + parentIdx) }
                    : null;
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: cur,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"Sparse_{i:D3}"),
                    ExternalRefs: refs));
            }

            summary.SparseNodeCount = sparseNodes;

            long leafShader = nextId++;
            long midLeft = nextId++;
            long midRight = nextId++;
            objects.Add(new SyntheticObjectDescriptor(leafShader, SyntheticAssetKind.Shader, "SubgraphLeaf"));
            objects.Add(new SyntheticObjectDescriptor(midLeft, SyntheticAssetKind.Shader, "SubgraphMidLeft", ExternalRefs: new[] { (0, leafShader) }));
            objects.Add(new SyntheticObjectDescriptor(midRight, SyntheticAssetKind.Shader, "SubgraphMidRight", ExternalRefs: new[] { (0, leafShader) }));

            for (int r = 0; r < reusedRoots; r++)
            {
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: nextId++,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"SubgraphRoot_{r:D4}"),
                    ExternalRefs: new[] { (0, midLeft), (0, midRight) }));
            }

            summary.ReusedSubgraphRootCount = reusedRoots;
            summary.ReusedSubgraphSharedLeafPathId = leafShader;
            summary.TotalObjectCount = objects.Count + externalObjects.Count;

            string primaryPath = Path.Combine(directory, primaryFileName);
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(
                primaryPath,
                objects,
                externalPaths: new[] { externalFileName },
                includeAssetBundleManifest: false,
                unityVersion: unityVersion,
                seed: seed,
                cancellationToken: cancellationToken);

            summary.GeneratedFiles.Add(primaryPath);
            return summary;
        }

        public static long StreamMillionsOfRelationsIntoSqlite(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            long relationCount,
            int nodeCount,
            ulong seed,
            CancellationToken cancellationToken = default,
            int batchSize = DefaultRelationBatchSize)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(signature);
            if (relationCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(relationCount), "Relation count must be non-negative.");
            }

            if (nodeCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(nodeCount), "Node count must be positive.");
            }

            if (batchSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");
            }

            string[] nodeIds = new string[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                nodeIds[i] = string.Create(CultureInfo.InvariantCulture, $"graph_corpus.assets#h#{i + 1}");
            }

            EnsureProjectRowExists(cache, folderPath, signature);

            var rng = new DeterministicPrng(seed);
            var batch = new SemanticAssetRelations();
            batch.AssetEdges.Capacity = batchSize;

            long written = 0L;
            int outDegreePerNode = (int)Math.Max(1L, Math.Min(nodeCount, (relationCount + nodeCount - 1L) / nodeCount));

            using (var session = cache.BeginSemanticStagingSession(folderPath, signature))
            {
                long currentSource = 0L;
                int slotIndex = 0;
                int offsetBase = rng.NextInt(1, Math.Max(2, nodeCount));

                while (written < relationCount)
                {
                    if ((written & 0x3FFFL) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    int srcIdx = (int)(currentSource % nodeCount);
                    int tgtIdx = (srcIdx + offsetBase + slotIndex) % nodeCount;
                    long srcPathId = srcIdx + 1L;
                    long tgtPathId = tgtIdx + 1L;

                    batch.AssetEdges.Add(new SemanticAssetEdgeRelation(
                        sourceAssetId: nodeIds[srcIdx],
                        edgeKind: "PPtr",
                        slotName: "m_Dependencies",
                        slotIndex: slotIndex,
                        targetAssetId: nodeIds[tgtIdx],
                        sourceFileId: 0,
                        sourcePathId: srcPathId,
                        targetFileId: 0,
                        targetPathId: tgtPathId,
                        isResolved: true));

                    written++;
                    slotIndex++;
                    if (slotIndex >= outDegreePerNode)
                    {
                        slotIndex = 0;
                        currentSource++;
                        if (currentSource >= nodeCount)
                        {
                            currentSource = 0L;
                            offsetBase = (offsetBase + 7) % Math.Max(1, nodeCount);
                        }
                    }

                    if (batch.AssetEdges.Count >= batchSize)
                    {
                        session.FlushBatch(batch, clearBatch: true);
                    }
                }

                if (batch.AssetEdges.Count > 0)
                {
                    session.FlushBatch(batch, clearBatch: true);
                }

                if (!session.Commit())
                {
                    throw new InvalidOperationException("Failed to commit staged semantic asset relations.");
                }
            }

            return CountPersistedAssetEdges(cache, folderPath, signature);
        }

        public static long CountPersistedAssetEdges(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(signature);

            string dbPath = cache.GetDbPath(folderPath);
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };

            using var conn = new SqliteConnection(builder.ConnectionString);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT COUNT(*)
                FROM AssetEdges ae
                INNER JOIN Projects p ON p.Id = ae.ProjectId
                WHERE p.SignatureHash = $sig;";
            cmd.Parameters.AddWithValue("$sig", signature);
            object? scalar = cmd.ExecuteScalar();
            return scalar == null || scalar == DBNull.Value ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        private static void EnsureProjectRowExists(SQLiteProjectIndexCache cache, string folderPath, string signature)
        {
            Directory.CreateDirectory(folderPath);
            var scan = ProjectScanner.ScanFolder(folderPath);
            bool saved = cache.SaveIndexCache(
                folderPath,
                signature,
                scan,
                unityVersion: "2022.3.20f1",
                handles: Array.Empty<AssetHandle>(),
                markIndexingCompleted: true);

            if (!saved)
            {
                throw new InvalidOperationException($"Failed to initialize SQLite project row for '{folderPath}'.");
            }
        }

        private static void WriteDeepChainTopology(
            string directory,
            int depth,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            var objects = new List<SyntheticObjectDescriptor>(depth + 1);
            for (int i = 0; i <= depth; i++)
            {
                long id = i + 1L;
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: id,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"DeepNode_{i:D5}"),
                    ExternalRefs: i < depth ? new[] { (0, id + 1L) } : null));
            }

            string path = Path.Combine(directory, "deep_chain.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "deep_chain.assets";
            summary.DeepChainDepth = depth;
            summary.DeepChainHeadPathId = 1L;
            summary.DeepChainTailPathId = depth + 1L;
            summary.TotalObjectCount = objects.Count;
        }

        private static void WriteCircularTopology(
            string directory,
            int count,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            var objects = new List<SyntheticObjectDescriptor>(count);
            long nextId = 1L;
            objects.Add(new SyntheticObjectDescriptor(nextId, SyntheticAssetKind.Shader, "SelfLoop", ExternalRefs: new[] { (0, nextId) }));
            nextId++;

            int cycleCount = 1;
            while (objects.Count + 3 <= count)
            {
                long a = nextId++;
                long b = nextId++;
                long c = nextId++;
                objects.Add(new SyntheticObjectDescriptor(a, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"Tri_{cycleCount}_A"), ExternalRefs: new[] { (0, b) }));
                objects.Add(new SyntheticObjectDescriptor(b, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"Tri_{cycleCount}_B"), ExternalRefs: new[] { (0, c) }));
                objects.Add(new SyntheticObjectDescriptor(c, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"Tri_{cycleCount}_C"), ExternalRefs: new[] { (0, a) }));
                cycleCount++;
            }

            string path = Path.Combine(directory, "cycles.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "cycles.assets";
            summary.CycleCount = cycleCount;
            summary.TotalObjectCount = objects.Count;
        }

        private static void WriteSharedTopology(
            string directory,
            int consumerCount,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            var objects = new List<SyntheticObjectDescriptor>(consumerCount + 2)
            {
                new(1L, SyntheticAssetKind.Shader, "SharedHub_1"),
                new(2L, SyntheticAssetKind.Shader, "SharedHub_2")
            };

            for (int i = 0; i < consumerCount; i++)
            {
                objects.Add(new SyntheticObjectDescriptor(
                    PathId: 3L + i,
                    Kind: SyntheticAssetKind.Shader,
                    Name: string.Create(CultureInfo.InvariantCulture, $"Consumer_{i:D5}"),
                    ExternalRefs: new[] { (0, 1L), (0, 2L) }));
            }

            string path = Path.Combine(directory, "shared.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "shared.assets";
            summary.SharedHubCount = 2;
            summary.SharedConsumerCount = consumerCount;
            summary.TotalObjectCount = objects.Count;
        }

        private static void WriteOrphanTopology(
            string directory,
            int count,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            var objects = new List<SyntheticObjectDescriptor>(count);
            for (int i = 0; i < count; i++)
            {
                objects.Add(new SyntheticObjectDescriptor(i + 1L, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"Orphan_{i:D5}")));
            }

            string path = Path.Combine(directory, "orphans.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "orphans.assets";
            summary.OrphanCount = count;
            summary.TotalObjectCount = count;
        }

        private static void WriteBrokenTopology(
            string directory,
            int count,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            var objects = new List<SyntheticObjectDescriptor>(count);
            for (int i = 0; i < count; i++)
            {
                bool externalMissing = (i & 1) == 1;
                var refs = externalMissing
                    ? new[] { (42, 100L + i) }
                    : new[] { (0, 888_000_000L + i) };
                objects.Add(new SyntheticObjectDescriptor(
                    i + 1L,
                    SyntheticAssetKind.Shader,
                    string.Create(CultureInfo.InvariantCulture, $"Broken_{i:D5}"),
                    ExternalRefs: refs));
            }

            string path = Path.Combine(directory, "broken.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "broken.assets";
            summary.BrokenReferenceCount = count;
            summary.TotalObjectCount = count;
        }

        private static void WriteExternalTopology(
            string directory,
            int count,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            const string targetName = "ext_target.assets";
            const string consumerName = "ext_consumer.assets";
            var targets = new List<SyntheticObjectDescriptor>(count);
            var consumers = new List<SyntheticObjectDescriptor>(count);
            for (int i = 0; i < count; i++)
            {
                long id = i + 1L;
                targets.Add(new SyntheticObjectDescriptor(id, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"ExtTarget_{i:D5}")));
                consumers.Add(new SyntheticObjectDescriptor(id, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"ExtConsumer_{i:D5}"), ExternalRefs: new[] { (1, id) }));
            }

            string targetPath = Path.Combine(directory, targetName);
            string consumerPath = Path.Combine(directory, consumerName);
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(targetPath, targets, unityVersion: unityVersion, cancellationToken: ct);
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(consumerPath, consumers, externalPaths: new[] { targetName }, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(targetPath);
            summary.GeneratedFiles.Add(consumerPath);
            summary.PrimaryFileName = consumerName;
            summary.ExternalTargetFileName = targetName;
            summary.ExternalReferenceCount = count;
            summary.TotalObjectCount = count * 2L;
        }

        private static void WriteDenseTopology(
            string directory,
            int nodeCount,
            ref DeterministicPrng rng,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            int degree = Math.Clamp(nodeCount - 1, 1, 24);
            var objects = new List<SyntheticObjectDescriptor>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                var refs = new (int FileId, long PathId)[degree];
                int start = rng.NextInt(1, nodeCount);
                for (int e = 0; e < degree; e++)
                {
                    int targetIdx = (i + start + e) % nodeCount;
                    if (targetIdx == i)
                    {
                        targetIdx = (targetIdx + 1) % nodeCount;
                    }

                    refs[e] = (0, targetIdx + 1L);
                }

                objects.Add(new SyntheticObjectDescriptor(i + 1L, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"Dense_{i:D4}"), ExternalRefs: refs));
            }

            string path = Path.Combine(directory, "dense.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "dense.assets";
            summary.DenseNodeCount = nodeCount;
            summary.DenseOutDegree = degree;
            summary.TotalObjectCount = nodeCount;
        }

        private static void WriteSparseTopology(
            string directory,
            int nodeCount,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            var objects = new List<SyntheticObjectDescriptor>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
            {
                (int FileId, long PathId)[]? refs = i > 0
                    ? new[] { (0, ((i - 1) / 2) + 1L) }
                    : null;
                objects.Add(new SyntheticObjectDescriptor(i + 1L, SyntheticAssetKind.Shader, string.Create(CultureInfo.InvariantCulture, $"Sparse_{i:D5}"), ExternalRefs: refs));
            }

            string path = Path.Combine(directory, "sparse.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "sparse.assets";
            summary.SparseNodeCount = nodeCount;
            summary.TotalObjectCount = nodeCount;
        }

        private static void WriteReusedSubgraphTopology(
            string directory,
            int rootCount,
            string unityVersion,
            GeneratedReferenceGraphSummary summary,
            CancellationToken ct)
        {
            var objects = new List<SyntheticObjectDescriptor>(rootCount + 3)
            {
                new(1L, SyntheticAssetKind.Shader, "TemplateLeaf"),
                new(2L, SyntheticAssetKind.Shader, "TemplateMidA", ExternalRefs: new[] { (0, 1L) }),
                new(3L, SyntheticAssetKind.Shader, "TemplateMidB", ExternalRefs: new[] { (0, 1L) })
            };

            for (int r = 0; r < rootCount; r++)
            {
                objects.Add(new SyntheticObjectDescriptor(
                    4L + r,
                    SyntheticAssetKind.Shader,
                    string.Create(CultureInfo.InvariantCulture, $"Root_{r:D5}"),
                    ExternalRefs: new[] { (0, 2L), (0, 3L) }));
            }

            string path = Path.Combine(directory, "reused_subgraph.assets");
            StreamingSyntheticUnityWriter.WriteSerializedFileStreaming(path, objects, unityVersion: unityVersion, cancellationToken: ct);
            summary.GeneratedFiles.Add(path);
            summary.PrimaryFileName = "reused_subgraph.assets";
            summary.ReusedSubgraphRootCount = rootCount;
            summary.ReusedSubgraphSharedLeafPathId = 1L;
            summary.TotalObjectCount = objects.Count;
        }
    }
}
