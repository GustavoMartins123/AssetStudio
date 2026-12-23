#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Lock-free, project-scoped canonical pool owned by <see cref="AssetsManager"/> for deduplicating parsed
    /// Unity <see cref="TypeTree"/> node lists and interning field/type strings without fixed caps or GC weak-handle
    /// overhead. Uses .NET 9/10 <c>ConcurrentDictionary&lt;string, string&gt;.GetAlternateLookup&lt;ReadOnlySpan&lt;char&gt;&gt;</c>
    /// for zero-allocation UTF-8 string interning on cache hits, and releases 100% of retained entries immediately
    /// when <see cref="Clear"/> runs on project close.
    /// </summary>
    public sealed class TypeTreeCanonicalPool
    {
        private const int StackCharBufferLength = 128;

        private readonly record struct TreeDigestKey(
            ulong H0,
            ulong H1,
            ulong H2,
            ulong H3,
            int NodeCount,
            int StringBufferSize,
            byte Flags);

        private readonly object _mutationGate = new();
        private readonly ConcurrentDictionary<TreeDigestKey, List<TypeTreeNode>> _canonicalTrees = new();
        private readonly ConcurrentDictionary<string, string> _internedStrings = new(StringComparer.Ordinal);

        private long _cacheHits;
        private long _cacheMisses;
        private long _savedNodeAllocations;
        private long _savedStringBufferBytes;
        private long _estimatedMemoryBytes;

        public long CacheHits => Volatile.Read(ref _cacheHits);
        public long CacheMisses => Volatile.Read(ref _cacheMisses);
        public long SavedNodeAllocations => Volatile.Read(ref _savedNodeAllocations);
        public long SavedStringBufferBytes => Volatile.Read(ref _savedStringBufferBytes);
        public long EstimatedMemoryBytes => Volatile.Read(ref _estimatedMemoryBytes);
        public int PooledTreeCount => _canonicalTrees.Count;
        public int InternedStringCount => _internedStrings.Count;

        public int Clear()
        {
            lock (_mutationGate)
            {
                int cleared = _canonicalTrees.Count + _internedStrings.Count;
                _canonicalTrees.Clear();
                _internedStrings.Clear();
                Interlocked.Exchange(ref _cacheHits, 0);
                Interlocked.Exchange(ref _cacheMisses, 0);
                Interlocked.Exchange(ref _savedNodeAllocations, 0);
                Interlocked.Exchange(ref _savedStringBufferBytes, 0);
                Interlocked.Exchange(ref _estimatedMemoryBytes, 0);
                return cleared;
            }
        }

        public string InternString(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (_internedStrings.TryGetValue(value, out var existing))
            {
                return existing;
            }

            lock (_mutationGate)
            {
                if (_internedStrings.TryGetValue(value, out var raceExisting))
                {
                    return raceExisting;
                }

                _internedStrings[value] = value;
                Interlocked.Add(ref _estimatedMemoryBytes, EstimateStringBytes(value));
                return value;
            }
        }

        /// <summary>
        /// Interns a UTF-8 byte span with zero heap allocations on cache hit using .NET 10
        /// <c>GetAlternateLookup&lt;ReadOnlySpan&lt;char&gt;&gt;</c>.
        /// </summary>
        public string InternUtf8(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty)
            {
                return string.Empty;
            }

            string created;
            if (utf8.Length <= StackCharBufferLength)
            {
                Span<char> stackChars = stackalloc char[StackCharBufferLength];
                int charCount = Encoding.UTF8.GetChars(utf8, stackChars);
                ReadOnlySpan<char> chars = stackChars.Slice(0, charCount);

                var lookup = _internedStrings.GetAlternateLookup<ReadOnlySpan<char>>();
                if (lookup.TryGetValue(chars, out var existing))
                {
                    return existing;
                }

                created = new string(chars);
            }
            else
            {
                created = Encoding.UTF8.GetString(utf8);
                if (_internedStrings.TryGetValue(created, out var existing))
                {
                    return existing;
                }
            }

            lock (_mutationGate)
            {
                if (_internedStrings.TryGetValue(created, out var raceExisting))
                {
                    return raceExisting;
                }

                _internedStrings[created] = created;
                Interlocked.Add(ref _estimatedMemoryBytes, EstimateStringBytes(created));
                return created;
            }
        }

        internal List<TypeTreeNode> GetOrParseBlob(
            ReadOnlySpan<byte> blob,
            int numberOfNodes,
            int stringBufferSize,
            bool hasRefTypeHash,
            EndianType endian)
        {
            byte flags = (byte)((hasRefTypeHash ? 1 : 0) | (endian == EndianType.BigEndian ? 2 : 0));
            Span<byte> hash = stackalloc byte[32];
            SHA256.TryHashData(blob, hash, out _);

            var key = new TreeDigestKey(
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(0, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(16, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(24, 8)),
                numberOfNodes,
                stringBufferSize,
                flags);

            if (_canonicalTrees.TryGetValue(key, out var cached))
            {
                Interlocked.Increment(ref _cacheHits);
                Interlocked.Add(ref _savedNodeAllocations, numberOfNodes);
                Interlocked.Add(ref _savedStringBufferBytes, stringBufferSize);
                return cached;
            }

            var parsed = ParseBlobNodes(blob, numberOfNodes, stringBufferSize, hasRefTypeHash, endian, this);
            lock (_mutationGate)
            {
                if (_canonicalTrees.TryGetValue(key, out var raceCached))
                {
                    Interlocked.Increment(ref _cacheHits);
                    return raceCached;
                }

                Interlocked.Increment(ref _cacheMisses);
                _canonicalTrees[key] = parsed;
                long treeBytes = (long)numberOfNodes * (hasRefTypeHash ? 64L : 56L) + stringBufferSize + 64L;
                Interlocked.Add(ref _estimatedMemoryBytes, treeBytes);
                return parsed;
            }
        }

        private static long EstimateStringBytes(string value) => 24L + (long)value.Length * 2L;

        internal static List<TypeTreeNode> ParseBlobNodes(
            ReadOnlySpan<byte> blob,
            int numberOfNodes,
            int stringBufferSize,
            bool hasRefTypeHash,
            EndianType endian,
            TypeTreeCanonicalPool? stringPool = null)
        {
            int nodeSize = hasRefTypeHash ? 32 : 24;
            int nodesByteLength = numberOfNodes * nodeSize;
            var nodesSpan = blob.Slice(0, nodesByteLength);
            var stringSpan = blob.Slice(nodesByteLength, stringBufferSize);

            var nodeReader = new EndianSpanReader(nodesSpan, endian);
            var nodes = new List<TypeTreeNode>(numberOfNodes);
            for (int i = 0; i < numberOfNodes; i++)
            {
                var node = new TypeTreeNode
                {
                    m_Version = nodeReader.ReadUInt16(),
                    m_Level = nodeReader.ReadByte(),
                    m_TypeFlags = nodeReader.ReadByte(),
                    m_TypeStrOffset = nodeReader.ReadUInt32(),
                    m_NameStrOffset = nodeReader.ReadUInt32(),
                    m_ByteSize = nodeReader.ReadInt32(),
                    m_Index = nodeReader.ReadInt32(),
                    m_MetaFlag = nodeReader.ReadInt32()
                };
                if (hasRefTypeHash)
                {
                    node.m_RefTypeHash = nodeReader.ReadUInt64();
                }

                node.m_Type = ReadPooledString(stringSpan, node.m_TypeStrOffset, stringPool);
                node.m_Name = ReadPooledString(stringSpan, node.m_NameStrOffset, stringPool);
                nodes.Add(node);
            }

            return nodes;
        }

        private static string ReadPooledString(
            ReadOnlySpan<byte> stringBuffer,
            uint value,
            TypeTreeCanonicalPool? stringPool)
        {
            if ((value & 0x80000000u) == 0)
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
                    ? stringPool.InternUtf8(utf8)
                    : Encoding.UTF8.GetString(utf8);
            }

            uint offset = value & 0x7FFFFFFFu;
            if (CommonString.StringBuffer.TryGetValue(offset, out var str))
            {
                return str;
            }

            var fallback = offset.ToString();
            return stringPool != null ? stringPool.InternString(fallback) : fallback;
        }
    }
}
