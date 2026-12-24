#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Project/session-scoped canonical pool owned by <see cref="AssetsManager"/> for deduplicating parsed
    /// Unity <see cref="TypeTree"/> node lists, canonical <see cref="TypeTreeNode"/> instances, field/type
    /// strings, and precomputed read/write plans while respecting full version, platform, endianness, and
    /// engine-variant isolation.
    /// </summary>
    public sealed class TypeTreeCanonicalPool : IDisposable
    {
        private const uint CommonStringBit = 0x80000000u;

        private readonly record struct BlobDigestKey(
            ulong H0,
            ulong H1,
            ulong H2,
            ulong H3,
            int NodeCount,
            int StringBufferSize,
            TypeTreeSchemaContext SchemaContext);

        private readonly record struct SemanticTreeDigestKey(
            ulong H0,
            ulong H1,
            ulong H2,
            ulong H3,
            int NodeCount,
            TypeTreeSchemaContext SchemaContext);

        private readonly record struct CanonicalNodeKey(
            int Version,
            int Level,
            int TypeFlags,
            uint CommonTypeOffset,
            uint CommonNameOffset,
            int ByteSize,
            int Index,
            int MetaFlag,
            ulong RefTypeHash,
            string TypeName,
            string FieldName);

        private static readonly ConditionalWeakTable<List<TypeTreeNode>, CanonicalTypeTreeMetadata> CanonicalMetadataTable = new();

        private static readonly int DefaultPoolConcurrency = Math.Min(4, Math.Max(1, Environment.ProcessorCount));

        private readonly object _mutationGate = new();
        private readonly SessionStringPool _sessionStrings;
        private readonly bool _ownsSessionStrings;

        private readonly ConcurrentDictionary<BlobDigestKey, List<TypeTreeNode>> _blobToCanonicalTree = new(DefaultPoolConcurrency, 31);
        private readonly ConcurrentDictionary<SemanticTreeDigestKey, List<TypeTreeNode>> _semanticTrees = new(DefaultPoolConcurrency, 31);
        private readonly ConcurrentDictionary<CanonicalNodeKey, TypeTreeNode> _canonicalNodes = new(DefaultPoolConcurrency, 63);

        private long _cacheHits;
        private long _cacheMisses;
        private long _semanticDeduplicationHits;
        private long _savedNodeAllocations;
        private long _savedNodeInstanceCount;
        private long _savedStringBufferBytes;
        private long _estimatedMemoryBytes;
        private long _estimatedBlobIndexBytes;
        private long _estimatedWritePlanBytes;
        private int _disposed;

        public TypeTreeCanonicalPool(SessionStringPool? sessionStrings = null)
        {
            if (sessionStrings != null)
            {
                _sessionStrings = sessionStrings;
                _ownsSessionStrings = false;
            }
            else
            {
                _sessionStrings = new SessionStringPool();
                _ownsSessionStrings = true;
            }
        }

        public long CacheHits => Volatile.Read(ref _cacheHits);
        public long CacheMisses => Volatile.Read(ref _cacheMisses);
        public long SemanticDeduplicationHits => Volatile.Read(ref _semanticDeduplicationHits);
        public long SavedNodeAllocations => Volatile.Read(ref _savedNodeAllocations);
        public long SavedNodeInstanceCount => Volatile.Read(ref _savedNodeInstanceCount);
        public long SavedStringBufferBytes => Volatile.Read(ref _savedStringBufferBytes);
        public long EstimatedMemoryBytes =>
            Volatile.Read(ref _estimatedMemoryBytes)
            + Volatile.Read(ref _estimatedBlobIndexBytes)
            + Math.Max(0L, Volatile.Read(ref _estimatedWritePlanBytes));
        public int PooledTreeCount => _semanticTrees.Count;
        public int PooledNodeCount => _canonicalNodes.Count;
        public int BlobIndexEntryCount => _blobToCanonicalTree.Count;
        public int InternedStringCount => _sessionStrings.UniqueStringCount;

        internal static bool TryGetCanonicalMetadata(
            List<TypeTreeNode> nodes,
            [NotNullWhen(true)] out CanonicalTypeTreeMetadata? metadata)
        {
            return CanonicalMetadataTable.TryGetValue(nodes, out metadata);
        }

        public int Clear()
        {
            lock (_mutationGate)
            {
                foreach (var tree in _semanticTrees.Values)
                {
                    if (CanonicalMetadataTable.TryGetValue(tree, out var meta))
                    {
                        meta.ClearWritePlans();
                    }
                }

                int cleared = _semanticTrees.Count + _canonicalNodes.Count + _blobToCanonicalTree.Count;
                long prevBytes = Volatile.Read(ref _estimatedMemoryBytes)
                    + Volatile.Read(ref _estimatedBlobIndexBytes)
                    + Math.Max(0L, Volatile.Read(ref _estimatedWritePlanBytes));
                _blobToCanonicalTree.Clear();
                _semanticTrees.Clear();
                _canonicalNodes.Clear();
                if (_ownsSessionStrings)
                {
                    cleared += _sessionStrings.Clear();
                }

                Interlocked.Exchange(ref _cacheHits, 0);
                Interlocked.Exchange(ref _cacheMisses, 0);
                Interlocked.Exchange(ref _semanticDeduplicationHits, 0);
                Interlocked.Exchange(ref _savedNodeAllocations, 0);
                Interlocked.Exchange(ref _savedNodeInstanceCount, 0);
                Interlocked.Exchange(ref _savedStringBufferBytes, 0);
                Interlocked.Exchange(ref _estimatedMemoryBytes, 0);
                Interlocked.Exchange(ref _estimatedBlobIndexBytes, 0);
                Interlocked.Exchange(ref _estimatedWritePlanBytes, 0);
                if (prevBytes > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, -prevBytes);
                }
                return cleared;
            }
        }

        /// <summary>
        /// Releases transient parse-time blob lookup indices and cached serialization write plans while
        /// keeping live canonical TypeTrees, nodes, and read plans intact.
        /// </summary>
        public long TrimTemporaryCaches()
        {
            lock (_mutationGate)
            {
                long freedBlobBytes = Interlocked.Exchange(ref _estimatedBlobIndexBytes, 0);
                _blobToCanonicalTree.Clear();

                long freedWritePlanBytes = 0;
                foreach (var tree in _semanticTrees.Values)
                {
                    if (CanonicalMetadataTable.TryGetValue(tree, out var meta))
                    {
                        freedWritePlanBytes += meta.ClearWritePlans();
                    }
                }

                if (_ownsSessionStrings)
                {
                    _sessionStrings.Compact();
                }

                long freedTotal = freedBlobBytes + freedWritePlanBytes;
                if (freedTotal > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, -freedTotal);
                }

                return freedTotal;
            }
        }

        private void OnWritePlanBytesDelta(long delta)
        {
            if (delta != 0)
            {
                Interlocked.Add(ref _estimatedWritePlanBytes, delta);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, delta);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Clear();
            if (_ownsSessionStrings)
            {
                _sessionStrings.Dispose();
            }
        }

        public string InternString(string? value) =>
            _sessionStrings.Intern(value, SessionStringCategory.PropertyName);

        public string InternString(string? value, SessionStringCategory category) =>
            _sessionStrings.Intern(value, category);

        public string InternUtf8(ReadOnlySpan<byte> utf8) =>
            _sessionStrings.InternUtf8(utf8, SessionStringCategory.PropertyName);

        public string InternUtf8(ReadOnlySpan<byte> utf8, SessionStringCategory category) =>
            _sessionStrings.InternUtf8(utf8, category);

        internal List<TypeTreeNode> GetOrParseBlob(
            ReadOnlySpan<byte> blob,
            int numberOfNodes,
            int stringBufferSize,
            bool hasRefTypeHash,
            EndianType endian) =>
            GetOrParseBlob(
                blob,
                numberOfNodes,
                stringBufferSize,
                hasRefTypeHash,
                endian,
                TypeTreeSchemaContext.ForBlob(hasRefTypeHash, endian));

        internal List<TypeTreeNode> GetOrParseBlob(
            ReadOnlySpan<byte> blob,
            int numberOfNodes,
            int stringBufferSize,
            bool hasRefTypeHash,
            EndianType endian,
            TypeTreeSchemaContext schemaContext)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.TryHashData(blob, hash, out _);

            var blobKey = new BlobDigestKey(
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(0, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(16, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(24, 8)),
                numberOfNodes,
                stringBufferSize,
                schemaContext);

            if (_blobToCanonicalTree.TryGetValue(blobKey, out var cached))
            {
                Interlocked.Increment(ref _cacheHits);
                Interlocked.Add(ref _savedNodeAllocations, numberOfNodes);
                Interlocked.Add(ref _savedStringBufferBytes, stringBufferSize);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.TypeTree);
                return cached;
            }

            var parsed = ParseBlobNodes(blob, numberOfNodes, stringBufferSize, hasRefTypeHash, endian, this, internCanonicalNodes: true);
            var semanticKey = ComputeSemanticDigestKey(parsed, schemaContext);

            if (_semanticTrees.TryGetValue(semanticKey, out var existingSemantic))
            {
                Interlocked.Increment(ref _cacheHits);
                Interlocked.Increment(ref _semanticDeduplicationHits);
                Interlocked.Add(ref _savedNodeAllocations, numberOfNodes);
                Interlocked.Add(ref _savedStringBufferBytes, stringBufferSize);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.TypeTree);

                lock (_mutationGate)
                {
                    if (Volatile.Read(ref _disposed) == 0
                        && _semanticTrees.TryGetValue(semanticKey, out var liveSemantic)
                        && ReferenceEquals(liveSemantic, existingSemantic)
                        && _blobToCanonicalTree.TryAdd(blobKey, existingSemantic))
                    {
                        Interlocked.Add(ref _estimatedBlobIndexBytes, 88L);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, 88L);
                    }
                }

                return existingSemantic;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return parsed;
            }

            var readPlan = TypeTreeReadPlan.Build(parsed, schemaContext);
            var metadata = new CanonicalTypeTreeMetadata(schemaContext, readPlan, OnWritePlanBytesDelta);

            lock (_mutationGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return parsed;
                }

                if (_semanticTrees.TryGetValue(semanticKey, out var raceSemantic))
                {
                    Interlocked.Increment(ref _cacheHits);
                    Interlocked.Increment(ref _semanticDeduplicationHits);
                    Interlocked.Add(ref _savedNodeAllocations, numberOfNodes);
                    Interlocked.Add(ref _savedStringBufferBytes, stringBufferSize);
                    if (_blobToCanonicalTree.TryAdd(blobKey, raceSemantic))
                    {
                        Interlocked.Add(ref _estimatedBlobIndexBytes, 88L);
                    }
                    return raceSemantic;
                }

                Interlocked.Increment(ref _cacheMisses);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.TypeTree);
                CanonicalMetadataTable.AddOrUpdate(parsed, metadata);
                _semanticTrees[semanticKey] = parsed;
                long addedBytes = 0;
                if (_blobToCanonicalTree.TryAdd(blobKey, parsed))
                {
                    Interlocked.Add(ref _estimatedBlobIndexBytes, 88L);
                    addedBytes += 88L;
                }
                long listBytes = 64L + (long)numberOfNodes * IntPtr.Size + readPlan.EstimateMemoryBytes();
                Interlocked.Add(ref _estimatedMemoryBytes, listBytes);
                addedBytes += listBytes;
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, addedBytes);
                return parsed;
            }
        }

        internal List<TypeTreeNode> GetOrInternNodes(List<TypeTreeNode> nodes, TypeTreeSchemaContext schemaContext)
        {
            if (nodes == null || nodes.Count == 0)
            {
                return nodes ?? [];
            }

            var canonicalized = new List<TypeTreeNode>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                canonicalized.Add(InternNode(nodes[i]));
            }

            var semanticKey = ComputeSemanticDigestKey(canonicalized, schemaContext);
            if (_semanticTrees.TryGetValue(semanticKey, out var existing))
            {
                Interlocked.Increment(ref _cacheHits);
                Interlocked.Increment(ref _semanticDeduplicationHits);
                Interlocked.Add(ref _savedNodeAllocations, nodes.Count);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.TypeTree);
                return existing;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return canonicalized;
            }

            var readPlan = TypeTreeReadPlan.Build(canonicalized, schemaContext);
            var metadata = new CanonicalTypeTreeMetadata(schemaContext, readPlan, OnWritePlanBytesDelta);

            lock (_mutationGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return canonicalized;
                }

                if (_semanticTrees.TryGetValue(semanticKey, out var raceExisting))
                {
                    Interlocked.Increment(ref _cacheHits);
                    Interlocked.Increment(ref _semanticDeduplicationHits);
                    Interlocked.Add(ref _savedNodeAllocations, nodes.Count);
                    return raceExisting;
                }

                Interlocked.Increment(ref _cacheMisses);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.TypeTree);
                CanonicalMetadataTable.AddOrUpdate(canonicalized, metadata);
                _semanticTrees[semanticKey] = canonicalized;
                long listBytes = 64L + (long)canonicalized.Count * IntPtr.Size + readPlan.EstimateMemoryBytes();
                Interlocked.Add(ref _estimatedMemoryBytes, listBytes);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, listBytes);
                return canonicalized;
            }
        }

        private TypeTreeNode InternNode(TypeTreeNode source)
        {
            string typeName = _sessionStrings.Intern(source.m_Type, SessionStringCategory.ClassName);
            string fieldName = _sessionStrings.Intern(source.m_Name, SessionStringCategory.PropertyName);
            uint commonTypeOffset = (source.m_TypeStrOffset & CommonStringBit) != 0 ? source.m_TypeStrOffset : 0u;
            uint commonNameOffset = (source.m_NameStrOffset & CommonStringBit) != 0 ? source.m_NameStrOffset : 0u;

            var key = new CanonicalNodeKey(
                Version: source.m_Version,
                Level: source.m_Level,
                TypeFlags: source.m_TypeFlags,
                CommonTypeOffset: commonTypeOffset,
                CommonNameOffset: commonNameOffset,
                ByteSize: source.m_ByteSize,
                Index: source.m_Index,
                MetaFlag: source.m_MetaFlag,
                RefTypeHash: source.m_RefTypeHash,
                TypeName: typeName,
                FieldName: fieldName);

            if (_canonicalNodes.TryGetValue(key, out var existing))
            {
                Interlocked.Increment(ref _savedNodeInstanceCount);
                return existing;
            }

            var canonical = new TypeTreeNode
            {
                m_Version = source.m_Version,
                m_Level = source.m_Level,
                m_TypeFlags = source.m_TypeFlags,
                m_TypeStrOffset = commonTypeOffset,
                m_NameStrOffset = commonNameOffset,
                m_ByteSize = source.m_ByteSize,
                m_Index = source.m_Index,
                m_MetaFlag = source.m_MetaFlag,
                m_RefTypeHash = source.m_RefTypeHash,
                m_Type = typeName,
                m_Name = fieldName
            };

            if (Volatile.Read(ref _disposed) != 0)
            {
                return canonical;
            }

            lock (_mutationGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return canonical;
                }

                if (_canonicalNodes.TryGetValue(key, out var raceExisting))
                {
                    Interlocked.Increment(ref _savedNodeInstanceCount);
                    return raceExisting;
                }

                _canonicalNodes[key] = canonical;
                Interlocked.Add(ref _estimatedMemoryBytes, 64L);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, 64L);
                return canonical;
            }
        }

        private TypeTreeNode InternParsedBlobNode(
            ushort version,
            byte level,
            byte typeFlags,
            uint rawTypeStrOffset,
            uint rawNameStrOffset,
            int byteSize,
            int index,
            int metaFlag,
            ulong refTypeHash,
            string typeName,
            string fieldName)
        {
            uint commonTypeOffset = (rawTypeStrOffset & CommonStringBit) != 0 ? rawTypeStrOffset : 0u;
            uint commonNameOffset = (rawNameStrOffset & CommonStringBit) != 0 ? rawNameStrOffset : 0u;

            var key = new CanonicalNodeKey(
                Version: version,
                Level: level,
                TypeFlags: typeFlags,
                CommonTypeOffset: commonTypeOffset,
                CommonNameOffset: commonNameOffset,
                ByteSize: byteSize,
                Index: index,
                MetaFlag: metaFlag,
                RefTypeHash: refTypeHash,
                TypeName: typeName,
                FieldName: fieldName);

            if (_canonicalNodes.TryGetValue(key, out var existing))
            {
                Interlocked.Increment(ref _savedNodeInstanceCount);
                return existing;
            }

            var canonical = new TypeTreeNode
            {
                m_Version = version,
                m_Level = level,
                m_TypeFlags = typeFlags,
                m_TypeStrOffset = commonTypeOffset,
                m_NameStrOffset = commonNameOffset,
                m_ByteSize = byteSize,
                m_Index = index,
                m_MetaFlag = metaFlag,
                m_RefTypeHash = refTypeHash,
                m_Type = typeName,
                m_Name = fieldName
            };

            if (Volatile.Read(ref _disposed) != 0)
            {
                return canonical;
            }

            lock (_mutationGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return canonical;
                }

                if (_canonicalNodes.TryGetValue(key, out var raceExisting))
                {
                    Interlocked.Increment(ref _savedNodeInstanceCount);
                    return raceExisting;
                }

                _canonicalNodes[key] = canonical;
                Interlocked.Add(ref _estimatedMemoryBytes, 64L);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.TypeTree, null, 64L);
                return canonical;
            }
        }

        private static SemanticTreeDigestKey ComputeSemanticDigestKey(
            List<TypeTreeNode> nodes,
            TypeTreeSchemaContext schemaContext)
        {
            int count = nodes.Count;
            long totalBytesLong = 0;
            for (int i = 0; i < count; i++)
            {
                var n = nodes[i];
                totalBytesLong += 48L + (long)(n.m_Type?.Length ?? 0) * sizeof(char) + (long)(n.m_Name?.Length ?? 0) * sizeof(char);
            }

            Span<byte> digest = stackalloc byte[32];
            if (totalBytesLong <= 262_144)
            {
                int totalBytes = (int)totalBytesLong;
                byte[]? rented = null;
                Span<byte> buf = totalBytes <= 1024
                    ? stackalloc byte[1024]
                    : (rented = ArrayPool<byte>.Shared.Rent(totalBytes));
                try
                {
                    int pos = 0;
                    for (int i = 0; i < count; i++)
                    {
                        pos = WriteSemanticNodeBytes(nodes[i], buf, pos);
                    }

                    SHA256.TryHashData(buf.Slice(0, pos), digest, out _);
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }
            else
            {
                using var incHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] scratch = ArrayPool<byte>.Shared.Rent(4096);
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        var n = nodes[i];
                        int needed = 48 + (n.m_Type?.Length ?? 0) * sizeof(char) + (n.m_Name?.Length ?? 0) * sizeof(char);
                        if (needed > scratch.Length)
                        {
                            ArrayPool<byte>.Shared.Return(scratch);
                            scratch = ArrayPool<byte>.Shared.Rent(needed);
                        }

                        int written = WriteSemanticNodeBytes(n, scratch, 0);
                        incHash.AppendData(scratch.AsSpan(0, written));
                    }

                    incHash.TryGetHashAndReset(digest, out _);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }

            return new SemanticTreeDigestKey(
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(0, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(8, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(16, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(24, 8)),
                count,
                schemaContext);
        }

        private static int WriteSemanticNodeBytes(TypeTreeNode node, Span<byte> destination, int offset)
        {
            uint commonTypeOffset = (node.m_TypeStrOffset & CommonStringBit) != 0 ? node.m_TypeStrOffset : 0u;
            uint commonNameOffset = (node.m_NameStrOffset & CommonStringBit) != 0 ? node.m_NameStrOffset : 0u;

            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), node.m_Version);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 4, 4), node.m_Level);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 8, 4), node.m_TypeFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(offset + 12, 4), commonTypeOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(offset + 16, 4), commonNameOffset);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 20, 4), node.m_ByteSize);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 24, 4), node.m_Index);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset + 28, 4), node.m_MetaFlag);
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(offset + 32, 8), node.m_RefTypeHash);
            offset += 40;

            string typeStr = node.m_Type ?? string.Empty;
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), typeStr.Length);
            offset += 4;
            if (typeStr.Length > 0)
            {
                ReadOnlySpan<byte> typeBytes = MemoryMarshal.AsBytes(typeStr.AsSpan());
                typeBytes.CopyTo(destination.Slice(offset, typeBytes.Length));
                offset += typeBytes.Length;
            }

            string nameStr = node.m_Name ?? string.Empty;
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), nameStr.Length);
            offset += 4;
            if (nameStr.Length > 0)
            {
                ReadOnlySpan<byte> nameBytes = MemoryMarshal.AsBytes(nameStr.AsSpan());
                nameBytes.CopyTo(destination.Slice(offset, nameBytes.Length));
                offset += nameBytes.Length;
            }

            return offset;
        }

        internal static List<TypeTreeNode> ParseBlobNodes(
            ReadOnlySpan<byte> blob,
            int numberOfNodes,
            int stringBufferSize,
            bool hasRefTypeHash,
            EndianType endian,
            TypeTreeCanonicalPool? stringPool = null,
            bool internCanonicalNodes = false)
        {
            int nodeSize = hasRefTypeHash ? 32 : 24;
            int nodesByteLength = numberOfNodes * nodeSize;
            var nodesSpan = blob.Slice(0, nodesByteLength);
            var stringSpan = blob.Slice(nodesByteLength, stringBufferSize);

            var nodeReader = new EndianSpanReader(nodesSpan, endian);
            var nodes = new List<TypeTreeNode>(numberOfNodes);
            for (int i = 0; i < numberOfNodes; i++)
            {
                ushort version = nodeReader.ReadUInt16();
                byte level = nodeReader.ReadByte();
                byte typeFlags = nodeReader.ReadByte();
                uint typeStrOffset = nodeReader.ReadUInt32();
                uint nameStrOffset = nodeReader.ReadUInt32();
                int byteSize = nodeReader.ReadInt32();
                int index = nodeReader.ReadInt32();
                int metaFlag = nodeReader.ReadInt32();
                ulong refTypeHash = hasRefTypeHash ? nodeReader.ReadUInt64() : 0UL;

                string typeName = ReadPooledString(stringSpan, typeStrOffset, stringPool, SessionStringCategory.ClassName);
                string fieldName = ReadPooledString(stringSpan, nameStrOffset, stringPool, SessionStringCategory.PropertyName);

                if (internCanonicalNodes && stringPool != null)
                {
                    nodes.Add(stringPool.InternParsedBlobNode(
                        version,
                        level,
                        typeFlags,
                        typeStrOffset,
                        nameStrOffset,
                        byteSize,
                        index,
                        metaFlag,
                        refTypeHash,
                        typeName,
                        fieldName));
                }
                else
                {
                    nodes.Add(new TypeTreeNode
                    {
                        m_Version = version,
                        m_Level = level,
                        m_TypeFlags = typeFlags,
                        m_TypeStrOffset = typeStrOffset,
                        m_NameStrOffset = nameStrOffset,
                        m_ByteSize = byteSize,
                        m_Index = index,
                        m_MetaFlag = metaFlag,
                        m_RefTypeHash = refTypeHash,
                        m_Type = typeName,
                        m_Name = fieldName
                    });
                }
            }

            return nodes;
        }

        private static string ReadPooledString(
            ReadOnlySpan<byte> stringBuffer,
            uint value,
            TypeTreeCanonicalPool? stringPool,
            SessionStringCategory category)
        {
            if ((value & CommonStringBit) == 0)
            {
                if (value >= (uint)stringBuffer.Length)
                {
                    throw new InvalidDataException($"Invalid TypeTree string offset {value} (string buffer size {stringBuffer.Length}).");
                }

                var slice = stringBuffer.Slice((int)value);
                int nullIdx = slice.IndexOf((byte)0);
                var utf8 = nullIdx >= 0 ? slice.Slice(0, nullIdx) : slice;
                if (utf8.IsEmpty)
                {
                    return string.Empty;
                }

                return stringPool != null
                    ? stringPool.InternUtf8(utf8, category)
                    : Encoding.UTF8.GetString(utf8);
            }

            uint offset = value & 0x7FFFFFFFu;
            if (CommonString.StringBuffer.TryGetValue(offset, out var str))
            {
                return str;
            }

            var fallback = offset.ToString();
            return stringPool != null ? stringPool.InternString(fallback, category) : fallback;
        }
    }
}
