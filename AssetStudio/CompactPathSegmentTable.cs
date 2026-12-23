#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Compact parent-pointer segment DAG for slash- and backslash-delimited UTF-8 directory paths.
    /// Stores each path segment once in a packed UTF-8 byte slab and represents each unique directory
    /// path as a fixed-size integer node referencing its parent and segment ID.
    /// Supports zero-copy backward segment-chain substring matching and lazy O(1) lexicographical rank comparison.
    /// </summary>
    public sealed class CompactPathSegmentTable
    {
        private const int DefaultInitialSegmentCapacity = 64;
        private const int DefaultInitialNodeCapacity = 64;
        private const int DefaultInitialSlabBytes = 4096;
        private const int MaxSlabBytes = 1024 * 1024;
        private const int MinSlabTrimSlackBytes = 65_536;

        // Packed _nodeMeta layout:
        // bits 0..23: total UTF-8 byte length (or LengthOverflowSentinel if >= 16 MiB)
        // bits 24..25: trailing separator (0 = none, 1 = '/', 2 = '\\')
        // bit 26: pure ASCII flag
        // bit 27: contains a ".fbx" segment flag
        private const uint LengthMask = 0x00FF_FFFFu;
        private const int LengthOverflowSentinel = 0x00FF_FFFF;
        private const int SepShift = 24;
        private const uint SepMask = 0x3u << SepShift;
        private const uint SepSlash = 1u << SepShift;
        private const uint SepBackslash = 2u << SepShift;
        private const uint MetaFlagAscii = 1u << 26;
        private const uint MetaFlagHasFbx = 1u << 27;

        private sealed class LexRankIndex
        {
            public readonly int NodeCount;
            public readonly int[] Ranks;
            public readonly int[] PrefixRangeEnds;

            public LexRankIndex(int nodeCount, int[] ranks, int[] prefixRangeEnds)
            {
                NodeCount = nodeCount;
                Ranks = ranks;
                PrefixRangeEnds = prefixRangeEnds;
            }
        }

        // Packed UTF-8 segment storage (segment ID 0 is reserved for empty)
        private List<byte[]> _slabs;
        private int _activeSlabIndex;
        private int _activeSlabOffset;
        private long _totalSlabAllocatedBytes;
        private int _nextSlabSize;

        private int[] _segSlabIndices;
        private int[] _segOffsets;
        private int[] _segLengths;
        private int[] _segNext;
        private int[] _segBuckets;
        private int _segmentCount;

        // Parent-pointer path nodes (node ID 0 is reserved for empty root)
        private int[] _nodeParentIds;
        private int[] _nodeSegmentIds;
        private uint[] _nodeMeta;
        private int[] _nodeNext;
        private int[] _nodeBuckets;
        private int _nodeCount;
        private Dictionary<int, int>? _overflowLengths;

        private LexRankIndex? _lexRankIndex;
        private long _totalLogicalPathBytes;

        public CompactPathSegmentTable(
            int initialSegmentCapacity = DefaultInitialSegmentCapacity,
            int initialNodeCapacity = DefaultInitialNodeCapacity)
        {
            int segCap = NextPowerOfTwo(Math.Max(16, initialSegmentCapacity));
            int nodeCap = NextPowerOfTwo(Math.Max(16, initialNodeCapacity));

            _slabs = new List<byte[]>(8) { new byte[DefaultInitialSlabBytes] };
            _activeSlabIndex = 0;
            _activeSlabOffset = 0;
            _totalSlabAllocatedBytes = DefaultInitialSlabBytes;
            _nextSlabSize = DefaultInitialSlabBytes * 4;

            _segSlabIndices = new int[segCap];
            _segOffsets = new int[segCap];
            _segLengths = new int[segCap];
            _segNext = new int[segCap];
            _segBuckets = new int[segCap];
            Array.Fill(_segBuckets, -1);
            _segNext[0] = -1;
            _segmentCount = 1;

            _nodeParentIds = new int[nodeCap];
            _nodeSegmentIds = new int[nodeCap];
            _nodeMeta = new uint[nodeCap];
            _nodeNext = new int[nodeCap];
            _nodeBuckets = new int[nodeCap];
            Array.Fill(_nodeBuckets, -1);
            _nodeMeta[0] = MetaFlagAscii;
            _nodeNext[0] = -1;
            _nodeCount = 1;
        }

        public int UniqueSegmentCount => Math.Max(0, _segmentCount - 1);
        public int UniquePathCount => Math.Max(0, _nodeCount - 1);
        public long LogicalUncompressedPathBytes => _totalLogicalPathBytes;

        public int GetOrAddPath(ReadOnlySpan<char> path)
        {
            if (path.IsEmpty)
            {
                return 0;
            }

            int maxUtf8 = Encoding.UTF8.GetMaxByteCount(path.Length);
            byte[]? rented = null;
            Span<byte> buf = maxUtf8 <= 512
                ? stackalloc byte[512]
                : (rented = ArrayPool<byte>.Shared.Rent(maxUtf8));
            try
            {
                int written = Encoding.UTF8.GetBytes(path, buf);
                return GetOrAddPathUtf8(buf.Slice(0, written));
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        public int GetOrAddPathUtf8(ReadOnlySpan<byte> utf8Path)
        {
            if (utf8Path.IsEmpty)
            {
                return 0;
            }

            int currentNode = 0;
            int offset = 0;
            int length = utf8Path.Length;
            while (offset < length)
            {
                int sepRel = utf8Path.Slice(offset).IndexOfAny((byte)'/', (byte)'\\');
                ReadOnlySpan<byte> segment;
                byte separator;
                if (sepRel >= 0)
                {
                    segment = utf8Path.Slice(offset, sepRel);
                    separator = utf8Path[offset + sepRel];
                    offset += sepRel + 1;
                }
                else
                {
                    segment = utf8Path.Slice(offset);
                    separator = 0;
                    offset = length;
                }

                int segId = segment.IsEmpty ? 0 : GetOrAddSegmentUtf8(segment);
                currentNode = GetOrAddChildNode(currentNode, segId, separator, segment);
            }

            return currentNode;
        }

        public int GetUtf8Length(int pathNodeId)
        {
            if (pathNodeId <= 0 || pathNodeId >= _nodeCount)
            {
                return 0;
            }

            int raw = (int)(_nodeMeta[pathNodeId] & LengthMask);
            if (raw != LengthOverflowSentinel)
            {
                return raw;
            }

            return _overflowLengths != null && _overflowLengths.TryGetValue(pathNodeId, out int exact)
                ? exact
                : 0;
        }

        public bool IsAscii(int pathNodeId)
        {
            if (pathNodeId <= 0 || pathNodeId >= _nodeCount)
            {
                return true;
            }

            return (_nodeMeta[pathNodeId] & MetaFlagAscii) != 0;
        }

        public bool HasFbxSegment(int pathNodeId)
        {
            if (pathNodeId <= 0 || pathNodeId >= _nodeCount)
            {
                return false;
            }

            return (_nodeMeta[pathNodeId] & MetaFlagHasFbx) != 0;
        }

        private byte GetNodeSeparator(int pathNodeId)
        {
            uint encoded = _nodeMeta[pathNodeId] & SepMask;
            return encoded switch
            {
                SepSlash => (byte)'/',
                SepBackslash => (byte)'\\',
                _ => 0
            };
        }

        private static uint EncodeSeparator(byte separator) => separator switch
        {
            (byte)'/' => SepSlash,
            (byte)'\\' => SepBackslash,
            _ => 0u
        };

        public int WritePathUtf8(int pathNodeId, Span<byte> destination)
        {
            if (pathNodeId <= 0 || pathNodeId >= _nodeCount)
            {
                return 0;
            }

            int totalLen = GetUtf8Length(pathNodeId);
            if (totalLen == 0)
            {
                return 0;
            }

            if (destination.Length < totalLen)
            {
                throw new ArgumentException($"Destination buffer ({destination.Length} B) is smaller than required path length ({totalLen} B).", nameof(destination));
            }

            int writePos = totalLen;
            int current = pathNodeId;
            while (current > 0)
            {
                byte sep = GetNodeSeparator(current);
                if (sep != 0)
                {
                    destination[--writePos] = sep;
                }

                int segId = _nodeSegmentIds[current];
                if (segId > 0)
                {
                    ReadOnlySpan<byte> segBytes = GetSegmentUtf8Span(segId);
                    writePos -= segBytes.Length;
                    segBytes.CopyTo(destination.Slice(writePos, segBytes.Length));
                }

                current = _nodeParentIds[current];
            }

            return totalLen;
        }

        public byte[] ToUtf8Array(int pathNodeId)
        {
            int len = GetUtf8Length(pathNodeId);
            if (len == 0)
            {
                return Array.Empty<byte>();
            }

            byte[] result = new byte[len];
            WritePathUtf8(pathNodeId, result);
            return result;
        }

        public string GetPathString(int pathNodeId)
        {
            int len = GetUtf8Length(pathNodeId);
            if (len == 0)
            {
                return string.Empty;
            }

            byte[]? rented = null;
            Span<byte> buf = len <= 512
                ? stackalloc byte[512]
                : (rented = ArrayPool<byte>.Shared.Rent(len));
            try
            {
                int written = WritePathUtf8(pathNodeId, buf.Slice(0, len));
                return Encoding.UTF8.GetString(buf.Slice(0, written));
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        public string GetConcatenatedString(int pathNodeId, ReadOnlySpan<byte> leafUtf8)
        {
            int dirLen = GetUtf8Length(pathNodeId);
            if (dirLen == 0)
            {
                return leafUtf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(leafUtf8);
            }

            if (leafUtf8.IsEmpty)
            {
                return GetPathString(pathNodeId);
            }

            int totalLen = dirLen + leafUtf8.Length;
            byte[]? rented = null;
            Span<byte> buf = totalLen <= 512
                ? stackalloc byte[512]
                : (rented = ArrayPool<byte>.Shared.Rent(totalLen));
            try
            {
                WritePathUtf8(pathNodeId, buf.Slice(0, dirLen));
                leafUtf8.CopyTo(buf.Slice(dirLen, leafUtf8.Length));
                return Encoding.UTF8.GetString(buf.Slice(0, totalLen));
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        public bool ContainsTwoPartOrdinalIgnoreCase(
            int dirNodeId,
            ReadOnlySpan<byte> leafUtf8,
            ReadOnlySpan<byte> upperAsciiNeedle,
            ReadOnlySpan<char> charNeedle,
            bool isAsciiNeedle,
            bool leafGuaranteedNoSeparators = false)
        {
            if (charNeedle.IsEmpty)
            {
                return false;
            }

            int dirLen = GetUtf8Length(dirNodeId);
            int totalLen = dirLen + leafUtf8.Length;
            if (totalLen < charNeedle.Length)
            {
                return false;
            }

            if (dirLen == 0)
            {
                return isAsciiNeedle && IsAsciiSpan(leafUtf8)
                    ? ContainsAsciiIgnoreCase(leafUtf8, upperAsciiNeedle)
                    : ContainsUtf16Fallback(ReadOnlySpan<byte>.Empty, leafUtf8, charNeedle);
            }

            bool dirAscii = IsAscii(dirNodeId);
            bool leafAscii = leafUtf8.IsEmpty || IsAsciiSpan(leafUtf8);

            if (isAsciiNeedle && dirAscii && leafAscii)
            {
                int needleLen = upperAsciiNeedle.Length;
                int lastSep = upperAsciiNeedle.LastIndexOfAny((byte)'/', (byte)'\\');
                bool leafNoSep = leafGuaranteedNoSeparators || leafUtf8.IsEmpty || leafUtf8.IndexOfAny((byte)'/', (byte)'\\') < 0;

                if (lastSep < 0 || !leafNoSep)
                {
                    if (leafUtf8.Length >= needleLen && ContainsAsciiIgnoreCase(leafUtf8, upperAsciiNeedle))
                    {
                        return true;
                    }
                }

                byte dirEndSep = GetNodeSeparator(dirNodeId);
                if (dirEndSep != 0 && leafNoSep)
                {
                    int[] parentIds = _nodeParentIds;
                    int[] segIds = _nodeSegmentIds;
                    uint[] metas = _nodeMeta;
                    int[] segLengths = _segLengths;

                    if (lastSep < 0)
                    {
                        int current = dirNodeId;
                        while (current > 0)
                        {
                            uint meta = metas[current];
                            int curLen = (int)(meta & LengthMask);
                            if (curLen != LengthOverflowSentinel && curLen < needleLen)
                            {
                                break;
                            }

                            int segId = segIds[current];
                            if (segId > 0 && segLengths[segId] >= needleLen)
                            {
                                if (ContainsAsciiIgnoreCase(GetSegmentUtf8SpanFast(segId), upperAsciiNeedle))
                                {
                                    return true;
                                }
                            }

                            current = parentIds[current];
                        }

                        return false;
                    }

                    ReadOnlySpan<byte> prefixWithSep = upperAsciiNeedle.Slice(0, lastSep + 1);
                    ReadOnlySpan<byte> tail = upperAsciiNeedle.Slice(lastSep + 1);
                    int tailLen = tail.Length;

                    // Subcase 1: match crosses dir -> leaf at lastSep
                    if (tailLen > 0
                        && tailLen <= leafUtf8.Length
                        && ToUpperAscii(leafUtf8[0]) == tail[0]
                        && ToUpperAscii(leafUtf8[tailLen - 1]) == tail[tailLen - 1]
                        && StartsWithAsciiIgnoreCase(leafUtf8, tail)
                        && NodePathEndsWithUpperAscii(dirNodeId, prefixWithSep))
                    {
                        return true;
                    }

                    // Subcase 2: match is entirely inside dir
                    if (tailLen == 0)
                    {
                        uint targetSepEncoded = EncodeSeparator(upperAsciiNeedle[lastSep]);
                        int current = dirNodeId;
                        while (current > 0)
                        {
                            uint meta = metas[current];
                            int curLen = (int)(meta & LengthMask);
                            if (curLen != LengthOverflowSentinel && curLen < needleLen)
                            {
                                break;
                            }

                            if ((meta & SepMask) == targetSepEncoded
                                && NodePathEndsWithUpperAscii(current, upperAsciiNeedle))
                            {
                                return true;
                            }

                            current = parentIds[current];
                        }

                        return false;
                    }
                    else
                    {
                        byte tailFirst = tail[0];
                        byte tailLast = tail[tailLen - 1];
                        int current = dirNodeId;
                        while (current > 0)
                        {
                            uint meta = metas[current];
                            int curLen = (int)(meta & LengthMask);
                            if (curLen != LengthOverflowSentinel && curLen < needleLen)
                            {
                                break;
                            }

                            int segId = segIds[current];
                            if (segId > 0 && segLengths[segId] >= tailLen)
                            {
                                ReadOnlySpan<byte> segBytes = GetSegmentUtf8SpanFast(segId);
                                if (ToUpperAscii(segBytes[0]) == tailFirst
                                    && ToUpperAscii(segBytes[tailLen - 1]) == tailLast
                                    && StartsWithAsciiIgnoreCase(segBytes, tail))
                                {
                                    int parent = parentIds[current];
                                    if (parent > 0 && NodePathEndsWithUpperAscii(parent, prefixWithSep))
                                    {
                                        return true;
                                    }
                                }
                            }

                            current = parentIds[current];
                        }

                        return false;
                    }
                }

                // General fallback when dir does not end in a separator or leaf contains slashes
                byte[]? rentedDir = null;
                Span<byte> dirBuf = dirLen <= 512
                    ? stackalloc byte[512]
                    : (rentedDir = ArrayPool<byte>.Shared.Rent(dirLen));
                try
                {
                    WritePathUtf8(dirNodeId, dirBuf.Slice(0, dirLen));
                    ReadOnlySpan<byte> dirSpan = dirBuf.Slice(0, dirLen);
                    if (dirSpan.Length >= needleLen && ContainsAsciiIgnoreCase(dirSpan, upperAsciiNeedle))
                    {
                        return true;
                    }

                    if (leafUtf8.IsEmpty)
                    {
                        return false;
                    }

                    int startMin = Math.Max(0, dirSpan.Length - needleLen + 1);
                    int startMax = Math.Min(dirSpan.Length - 1, totalLen - needleLen);
                    for (int start = startMin; start <= startMax; start++)
                    {
                        bool matched = true;
                        for (int j = 0; j < needleLen; j++)
                        {
                            int pos = start + j;
                            byte b = pos < dirSpan.Length ? dirSpan[pos] : leafUtf8[pos - dirSpan.Length];
                            if (ToUpperAscii(b) != upperAsciiNeedle[j])
                            {
                                matched = false;
                                break;
                            }
                        }

                        if (matched)
                        {
                            return true;
                        }
                    }

                    return false;
                }
                finally
                {
                    if (rentedDir != null)
                    {
                        ArrayPool<byte>.Shared.Return(rentedDir);
                    }
                }
            }

            byte[]? rentedFallback = null;
            Span<byte> fallbackBuf = dirLen <= 512
                ? stackalloc byte[512]
                : (rentedFallback = ArrayPool<byte>.Shared.Rent(dirLen));
            try
            {
                WritePathUtf8(dirNodeId, fallbackBuf.Slice(0, dirLen));
                return ContainsUtf16Fallback(fallbackBuf.Slice(0, dirLen), leafUtf8, charNeedle);
            }
            finally
            {
                if (rentedFallback != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedFallback);
                }
            }
        }

        private bool NodePathEndsWithUpperAscii(int nodeId, ReadOnlySpan<byte> upperSuffix)
        {
            int rem = upperSuffix.Length;
            int current = nodeId;
            while (rem > 0)
            {
                if (current <= 0 || GetUtf8Length(current) < rem)
                {
                    return false;
                }

                byte sep = GetNodeSeparator(current);
                if (sep != 0)
                {
                    if (sep != upperSuffix[rem - 1])
                    {
                        return false;
                    }

                    rem--;
                    if (rem == 0)
                    {
                        return true;
                    }
                }

                int segId = _nodeSegmentIds[current];
                if (segId > 0)
                {
                    ReadOnlySpan<byte> seg = GetSegmentUtf8Span(segId);
                    int toCompare = Math.Min(rem, seg.Length);
                    int segStart = seg.Length - toCompare;
                    int sufStart = rem - toCompare;
                    for (int k = 0; k < toCompare; k++)
                    {
                        if (ToUpperAscii(seg[segStart + k]) != upperSuffix[sufStart + k])
                        {
                            return false;
                        }
                    }

                    rem -= toCompare;
                }

                current = _nodeParentIds[current];
            }

            return true;
        }

        public int CompareTwoPartOrdinalIgnoreCase(
            int leftDirId,
            ReadOnlySpan<byte> leftLeaf,
            int rightDirId,
            ReadOnlySpan<byte> rightLeaf)
        {
            if (leftDirId == rightDirId)
            {
                bool leftEmptySame = leftDirId <= 0 && leftLeaf.IsEmpty;
                bool rightEmptySame = rightDirId <= 0 && rightLeaf.IsEmpty;
                if (leftEmptySame && rightEmptySame)
                {
                    return 0;
                }
                if (leftEmptySame)
                {
                    return 1;
                }
                if (rightEmptySame)
                {
                    return -1;
                }

                return CompareUtf8OrdinalIgnoreCase(leftLeaf, rightLeaf);
            }

            int leftDirLen = GetUtf8Length(leftDirId);
            int rightDirLen = GetUtf8Length(rightDirId);
            bool leftEmpty = leftDirLen == 0 && leftLeaf.IsEmpty;
            bool rightEmpty = rightDirLen == 0 && rightLeaf.IsEmpty;
            if (leftEmpty && rightEmpty)
            {
                return 0;
            }
            if (leftEmpty)
            {
                return 1;
            }
            if (rightEmpty)
            {
                return -1;
            }

            // O(1) exact comparison via lazy lexicographical rank + contiguous prefix-range index.
            if (leftDirLen > 0 && rightDirLen > 0)
            {
                LexRankIndex rankIndex = GetOrBuildLexRankIndex();
                int lr = rankIndex.Ranks[leftDirId];
                int rr = rankIndex.Ranks[rightDirId];
                if (lr == rr)
                {
                    return CompareUtf8OrdinalIgnoreCase(leftLeaf, rightLeaf);
                }

                if (lr < rr)
                {
                    if (rr > rankIndex.PrefixRangeEnds[leftDirId])
                    {
                        return -1;
                    }
                }
                else if (lr > rankIndex.PrefixRangeEnds[rightDirId])
                {
                    return 1;
                }
            }

            // Exact fallback when one directory is a prefix of the other or one side has no directory.
            byte[]? rentedLeft = null;
            byte[]? rentedRight = null;
            Span<byte> leftStack = stackalloc byte[512];
            Span<byte> rightStack = stackalloc byte[512];
            Span<byte> leftDirBuf = leftDirLen == 0
                ? Span<byte>.Empty
                : (leftDirLen <= leftStack.Length
                    ? leftStack.Slice(0, leftDirLen)
                    : (rentedLeft = ArrayPool<byte>.Shared.Rent(leftDirLen)).AsSpan(0, leftDirLen));
            Span<byte> rightDirBuf = rightDirLen == 0
                ? Span<byte>.Empty
                : (rightDirLen <= rightStack.Length
                    ? rightStack.Slice(0, rightDirLen)
                    : (rentedRight = ArrayPool<byte>.Shared.Rent(rightDirLen)).AsSpan(0, rightDirLen));
            try
            {
                if (leftDirLen > 0)
                {
                    WritePathUtf8(leftDirId, leftDirBuf);
                }

                if (rightDirLen > 0)
                {
                    WritePathUtf8(rightDirId, rightDirBuf);
                }

                return CompareUtf8TwoPartOrdinalIgnoreCase(leftDirBuf, leftLeaf, rightDirBuf, rightLeaf);
            }
            finally
            {
                if (rentedLeft != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedLeft);
                }

                if (rentedRight != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedRight);
                }
            }
        }

        private LexRankIndex GetOrBuildLexRankIndex()
        {
            var existing = Volatile.Read(ref _lexRankIndex);
            if (existing != null && existing.NodeCount == _nodeCount)
            {
                return existing;
            }

            var built = BuildLexRankIndex();
            Volatile.Write(ref _lexRankIndex, built);
            return built;
        }

        private LexRankIndex BuildLexRankIndex()
        {
            int nodeCount = _nodeCount;
            if (nodeCount <= 1)
            {
                return new LexRankIndex(nodeCount, new int[nodeCount], new int[nodeCount]);
            }

            if (TryBuildLexRankIndexViaTreeDfs(nodeCount, out var dfsIndex))
            {
                return dfsIndex;
            }

            return BuildLexRankIndexFlatFallback(nodeCount);
        }

        private readonly struct ChildNodeComparer : IComparer<int>
        {
            private readonly CompactPathSegmentTable _table;

            public ChildNodeComparer(CompactPathSegmentTable table)
            {
                _table = table;
            }

            public int Compare(int a, int b) => _table.CompareNodeSegmentAndSepOrdinalIgnoreCase(a, b);
        }

        private readonly struct FlatUtf8NodeComparer : IComparer<int>
        {
            private readonly byte[] _flatBytes;
            private readonly int[] _offsets;
            private readonly int[] _lengths;

            public FlatUtf8NodeComparer(byte[] flatBytes, int[] offsets, int[] lengths)
            {
                _flatBytes = flatBytes;
                _offsets = offsets;
                _lengths = lengths;
            }

            public int Compare(int a, int b) => CompareUtf8OrdinalIgnoreCase(
                _flatBytes.AsSpan(_offsets[a], _lengths[a]),
                _flatBytes.AsSpan(_offsets[b], _lengths[b]));
        }

        private int CompareNodeSegmentAndSepOrdinalIgnoreCase(int leftNodeId, int rightNodeId)
        {
            int leftSegId = _nodeSegmentIds[leftNodeId];
            int rightSegId = _nodeSegmentIds[rightNodeId];
            ReadOnlySpan<byte> leftSeg = leftSegId > 0 ? GetSegmentUtf8SpanFast(leftSegId) : ReadOnlySpan<byte>.Empty;
            ReadOnlySpan<byte> rightSeg = rightSegId > 0 ? GetSegmentUtf8SpanFast(rightSegId) : ReadOnlySpan<byte>.Empty;
            byte leftSep = GetNodeSeparator(leftNodeId);
            byte rightSep = GetNodeSeparator(rightNodeId);

            int leftLen = leftSeg.Length + (leftSep != 0 ? 1 : 0);
            int rightLen = rightSeg.Length + (rightSep != 0 ? 1 : 0);
            int minLen = Math.Min(leftLen, rightLen);

            for (int i = 0; i < minLen; i++)
            {
                byte lb = i < leftSeg.Length ? leftSeg[i] : leftSep;
                byte rb = i < rightSeg.Length ? rightSeg[i] : rightSep;
                if (lb == rb)
                {
                    continue;
                }

                if (((lb | rb) & 0x80) != 0)
                {
                    ReadOnlySpan<byte> lSep = leftSep == (byte)'/'
                        ? "/"u8
                        : (leftSep == (byte)'\\' ? "\\"u8 : ReadOnlySpan<byte>.Empty);
                    ReadOnlySpan<byte> rSep = rightSep == (byte)'/'
                        ? "/"u8
                        : (rightSep == (byte)'\\' ? "\\"u8 : ReadOnlySpan<byte>.Empty);
                    return CompareUtf16Fallback(leftSeg, lSep, rightSeg, rSep);
                }

                int cmp = ToUpperAscii(lb) - ToUpperAscii(rb);
                if (cmp != 0)
                {
                    return cmp;
                }
            }

            return leftLen.CompareTo(rightLen);
        }

        private bool TryBuildLexRankIndexViaTreeDfs(int nodeCount, out LexRankIndex index)
        {
            // Fast O(N) tree DFS: valid when every node terminates with a separator and no two siblings
            // collide case-insensitively under the same parent.
            int[] childCounts = ArrayPool<int>.Shared.Rent(nodeCount);
            int[] childStarts = ArrayPool<int>.Shared.Rent(nodeCount + 1);
            int[] childWrite = ArrayPool<int>.Shared.Rent(nodeCount);
            int[] children = ArrayPool<int>.Shared.Rent(nodeCount);
            int[] dfsNodes = ArrayPool<int>.Shared.Rent(nodeCount);
            int[] dfsPhase = ArrayPool<int>.Shared.Rent(nodeCount);
            try
            {
                Array.Clear(childCounts, 0, nodeCount);
                for (int id = 1; id < nodeCount; id++)
                {
                    if ((_nodeMeta[id] & SepMask) == 0)
                    {
                        index = null!;
                        return false;
                    }

                    childCounts[_nodeParentIds[id]]++;
                }

                int running = 0;
                for (int p = 0; p < nodeCount; p++)
                {
                    childStarts[p] = running;
                    childWrite[p] = running;
                    running += childCounts[p];
                }
                childStarts[nodeCount] = running;

                for (int id = 1; id < nodeCount; id++)
                {
                    int p = _nodeParentIds[id];
                    children[childWrite[p]++] = id;
                }

                var comparer = new ChildNodeComparer(this);
                for (int p = 0; p < nodeCount; p++)
                {
                    int count = childCounts[p];
                    if (count <= 1)
                    {
                        continue;
                    }

                    int start = childStarts[p];
                    if (count == 2)
                    {
                        int cmp = CompareNodeSegmentAndSepOrdinalIgnoreCase(children[start], children[start + 1]);
                        if (cmp == 0)
                        {
                            index = null!;
                            return false;
                        }
                        if (cmp > 0)
                        {
                            (children[start], children[start + 1]) = (children[start + 1], children[start]);
                        }
                    }
                    else
                    {
                        Array.Sort(children, start, count, comparer);
                        for (int k = 1; k < count; k++)
                        {
                            if (CompareNodeSegmentAndSepOrdinalIgnoreCase(children[start + k - 1], children[start + k]) == 0)
                            {
                                index = null!;
                                return false;
                            }
                        }
                    }
                }

                int[] ranks = new int[nodeCount];
                int[] prefixRangeEnds = new int[nodeCount];
                int nextRank = 0;
                int sp = 0;
                dfsNodes[sp] = 0;
                dfsPhase[sp] = childStarts[0];
                sp++;

                while (sp > 0)
                {
                    int top = sp - 1;
                    int cur = dfsNodes[top];
                    int nextChildPos = dfsPhase[top];
                    int endChildPos = childStarts[cur + 1];
                    if (nextChildPos < endChildPos)
                    {
                        int child = children[nextChildPos];
                        dfsPhase[top] = nextChildPos + 1;
                        ranks[child] = nextRank++;
                        dfsNodes[sp] = child;
                        dfsPhase[sp] = childStarts[child];
                        sp++;
                    }
                    else
                    {
                        if (cur > 0)
                        {
                            prefixRangeEnds[cur] = nextRank - 1;
                        }

                        sp--;
                    }
                }

                index = new LexRankIndex(nodeCount, ranks, prefixRangeEnds);
                return true;
            }
            finally
            {
                ArrayPool<int>.Shared.Return(childCounts);
                ArrayPool<int>.Shared.Return(childStarts);
                ArrayPool<int>.Shared.Return(childWrite);
                ArrayPool<int>.Shared.Return(children);
                ArrayPool<int>.Shared.Return(dfsNodes);
                ArrayPool<int>.Shared.Return(dfsPhase);
            }
        }

        private LexRankIndex BuildLexRankIndexFlatFallback(int nodeCount)
        {
            int pathCount = nodeCount - 1;
            long totalBytesLong = 0;
            for (int id = 1; id < nodeCount; id++)
            {
                totalBytesLong += GetUtf8Length(id);
            }

            int[] offsets = ArrayPool<int>.Shared.Rent(nodeCount);
            int[] lengths = ArrayPool<int>.Shared.Rent(nodeCount);
            int[] order = ArrayPool<int>.Shared.Rent(pathCount);
            byte[] flatBytes = totalBytesLong > 0 && totalBytesLong <= int.MaxValue
                ? ArrayPool<byte>.Shared.Rent((int)totalBytesLong)
                : Array.Empty<byte>();
            try
            {
                offsets[0] = 0;
                lengths[0] = 0;
                int cursor = 0;
                bool useFlat = totalBytesLong <= int.MaxValue;
                if (useFlat)
                {
                    for (int id = 1; id < nodeCount; id++)
                    {
                        int parentId = _nodeParentIds[id];
                        int parentLen = lengths[parentId];
                        int segId = _nodeSegmentIds[id];
                        ReadOnlySpan<byte> seg = segId > 0 ? GetSegmentUtf8SpanFast(segId) : ReadOnlySpan<byte>.Empty;
                        byte sep = GetNodeSeparator(id);

                        offsets[id] = cursor;
                        if (parentLen > 0)
                        {
                            Buffer.BlockCopy(flatBytes, offsets[parentId], flatBytes, cursor, parentLen);
                            cursor += parentLen;
                        }
                        if (!seg.IsEmpty)
                        {
                            seg.CopyTo(flatBytes.AsSpan(cursor, seg.Length));
                            cursor += seg.Length;
                        }
                        if (sep != 0)
                        {
                            flatBytes[cursor++] = sep;
                        }

                        lengths[id] = cursor - offsets[id];
                        order[id - 1] = id;
                    }
                }
                else
                {
                    for (int id = 1; id < nodeCount; id++)
                    {
                        order[id - 1] = id;
                    }
                }

                if (useFlat)
                {
                    Array.Sort(order, 0, pathCount, new FlatUtf8NodeComparer(flatBytes, offsets, lengths));
                }
                else
                {
                    Array.Sort(order, 0, pathCount, Comparer<int>.Create((a, b) =>
                        StringComparer.OrdinalIgnoreCase.Compare(GetPathString(a), GetPathString(b))));
                }

                int[] ranks = new int[nodeCount];
                int[] repNodeByRank = ArrayPool<int>.Shared.Rent(pathCount);
                int[] prefixEndByRank = ArrayPool<int>.Shared.Rent(pathCount);
                int[] stack = ArrayPool<int>.Shared.Rent(pathCount);
                try
                {
                    int prevNode = order[0];
                    ranks[prevNode] = 0;
                    repNodeByRank[0] = prevNode;
                    int distinctRanks = 1;

                    for (int k = 1; k < pathCount; k++)
                    {
                        int nodeId = order[k];
                        bool equal = useFlat
                            ? CompareUtf8OrdinalIgnoreCase(
                                flatBytes.AsSpan(offsets[prevNode], lengths[prevNode]),
                                flatBytes.AsSpan(offsets[nodeId], lengths[nodeId])) == 0
                            : string.Equals(GetPathString(prevNode), GetPathString(nodeId), StringComparison.OrdinalIgnoreCase);
                        if (equal)
                        {
                            ranks[nodeId] = distinctRanks - 1;
                        }
                        else
                        {
                            ranks[nodeId] = distinctRanks;
                            repNodeByRank[distinctRanks] = nodeId;
                            distinctRanks++;
                            prevNode = nodeId;
                        }
                    }

                    int sp = 0;
                    for (int r = 0; r < distinctRanks; r++)
                    {
                        int curNode = repNodeByRank[r];
                        while (sp > 0)
                        {
                            int topRank = stack[sp - 1];
                            int topNode = repNodeByRank[topRank];
                            bool isPrefix = useFlat
                                ? IsUtf8PrefixOrdinalIgnoreCase(
                                    flatBytes.AsSpan(offsets[topNode], lengths[topNode]),
                                    flatBytes.AsSpan(offsets[curNode], lengths[curNode]))
                                : GetPathString(curNode).StartsWith(GetPathString(topNode), StringComparison.OrdinalIgnoreCase);
                            if (isPrefix)
                            {
                                break;
                            }

                            prefixEndByRank[topRank] = r - 1;
                            sp--;
                        }

                        stack[sp++] = r;
                    }

                    while (sp > 0)
                    {
                        prefixEndByRank[stack[--sp]] = distinctRanks - 1;
                    }

                    int[] prefixRangeEnds = new int[nodeCount];
                    for (int id = 1; id < nodeCount; id++)
                    {
                        prefixRangeEnds[id] = prefixEndByRank[ranks[id]];
                    }

                    return new LexRankIndex(nodeCount, ranks, prefixRangeEnds);
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(repNodeByRank);
                    ArrayPool<int>.Shared.Return(prefixEndByRank);
                    ArrayPool<int>.Shared.Return(stack);
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(offsets);
                ArrayPool<int>.Shared.Return(lengths);
                ArrayPool<int>.Shared.Return(order);
                if (flatBytes.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(flatBytes);
                }
            }
        }

        public void Clear()
        {
            int segCap = NextPowerOfTwo(DefaultInitialSegmentCapacity);
            int nodeCap = NextPowerOfTwo(DefaultInitialNodeCapacity);

            _slabs = new List<byte[]>(8) { new byte[DefaultInitialSlabBytes] };
            _activeSlabIndex = 0;
            _activeSlabOffset = 0;
            _totalSlabAllocatedBytes = DefaultInitialSlabBytes;
            _nextSlabSize = DefaultInitialSlabBytes * 4;

            _segSlabIndices = new int[segCap];
            _segOffsets = new int[segCap];
            _segLengths = new int[segCap];
            _segNext = new int[segCap];
            _segBuckets = new int[segCap];
            Array.Fill(_segBuckets, -1);
            _segNext[0] = -1;
            _segmentCount = 1;

            _nodeParentIds = new int[nodeCap];
            _nodeSegmentIds = new int[nodeCap];
            _nodeMeta = new uint[nodeCap];
            _nodeNext = new int[nodeCap];
            _nodeBuckets = new int[nodeCap];
            Array.Fill(_nodeBuckets, -1);
            _nodeMeta[0] = MetaFlagAscii;
            _nodeNext[0] = -1;
            _nodeCount = 1;
            _overflowLengths = null;
            Volatile.Write(ref _lexRankIndex, null);
            _totalLogicalPathBytes = 0;
        }

        public void TrimExcess()
        {
            Volatile.Write(ref _lexRankIndex, null);

            if (_activeSlabIndex >= 0 && _activeSlabIndex < _slabs.Count)
            {
                byte[] active = _slabs[_activeSlabIndex];
                int slack = active.Length - _activeSlabOffset;
                if (slack >= MinSlabTrimSlackBytes && _activeSlabOffset > 0)
                {
                    int trimmedLen = Math.Max(DefaultInitialSlabBytes, _activeSlabOffset);
                    if (trimmedLen < active.Length)
                    {
                        byte[] shrunk = new byte[trimmedLen];
                        Buffer.BlockCopy(active, 0, shrunk, 0, _activeSlabOffset);
                        _slabs[_activeSlabIndex] = shrunk;
                        _totalSlabAllocatedBytes -= (active.Length - trimmedLen);
                    }
                }
            }

            _slabs.TrimExcess();

            if (_segOffsets.Length > _segmentCount && (_segOffsets.Length - _segmentCount) > Math.Max(256, _segmentCount / 4))
            {
                int targetSeg = Math.Max(1, _segmentCount);
                Array.Resize(ref _segSlabIndices, targetSeg);
                Array.Resize(ref _segOffsets, targetSeg);
                Array.Resize(ref _segLengths, targetSeg);
                Array.Resize(ref _segNext, targetSeg);
            }

            if (_nodeParentIds.Length > _nodeCount && (_nodeParentIds.Length - _nodeCount) > Math.Max(256, _nodeCount / 4))
            {
                int targetNode = Math.Max(1, _nodeCount);
                Array.Resize(ref _nodeParentIds, targetNode);
                Array.Resize(ref _nodeSegmentIds, targetNode);
                Array.Resize(ref _nodeMeta, targetNode);
                Array.Resize(ref _nodeNext, targetNode);
            }
        }

        public long EstimateMemoryBytes()
        {
            long total = _totalSlabAllocatedBytes;
            total += (long)_slabs.Capacity * IntPtr.Size;
            total += (long)_segSlabIndices.Length * sizeof(int);
            total += (long)_segOffsets.Length * sizeof(int);
            total += (long)_segLengths.Length * sizeof(int);
            total += (long)_segNext.Length * sizeof(int);
            total += (long)_segBuckets.Length * sizeof(int);

            total += (long)_nodeParentIds.Length * sizeof(int);
            total += (long)_nodeSegmentIds.Length * sizeof(int);
            total += (long)_nodeMeta.Length * sizeof(uint);
            total += (long)_nodeNext.Length * sizeof(int);
            total += (long)_nodeBuckets.Length * sizeof(int);

            var lex = Volatile.Read(ref _lexRankIndex);
            if (lex != null)
            {
                total += 48L + (long)lex.Ranks.Length * sizeof(int) + (long)lex.PrefixRangeEnds.Length * sizeof(int);
            }

            if (_overflowLengths != null && _overflowLengths.Count > 0)
            {
                total += 64L + (long)_overflowLengths.Count * 16L;
            }

            return total;
        }

        private ReadOnlySpan<byte> GetSegmentUtf8SpanFast(int segId)
        {
            return _slabs[_segSlabIndices[segId]].AsSpan(_segOffsets[segId], _segLengths[segId]);
        }

        private ReadOnlySpan<byte> GetSegmentUtf8Span(int segId)
        {
            if (segId <= 0 || segId >= _segmentCount)
            {
                return ReadOnlySpan<byte>.Empty;
            }

            int len = _segLengths[segId];
            return len <= 0 ? ReadOnlySpan<byte>.Empty : _slabs[_segSlabIndices[segId]].AsSpan(_segOffsets[segId], len);
        }

        private int GetOrAddSegmentUtf8(ReadOnlySpan<byte> utf8Span)
        {
            int byteLen = utf8Span.Length;
            if (byteLen == 0)
            {
                return 0;
            }

            int hash = ComputeUtf8Hash(utf8Span);
            int bucket = hash & (_segBuckets.Length - 1);

            for (int id = _segBuckets[bucket]; id != -1; id = _segNext[id])
            {
                if (_segLengths[id] == byteLen
                    && _slabs[_segSlabIndices[id]].AsSpan(_segOffsets[id], byteLen).SequenceEqual(utf8Span))
                {
                    return id;
                }
            }

            if (_segmentCount + 1 > ((long)_segBuckets.Length * 3) >> 2 && _segBuckets.Length <= 0x20000000)
            {
                RehashSegments(_segBuckets.Length * 2);
                bucket = hash & (_segBuckets.Length - 1);
            }

            int newId = _segmentCount++;
            EnsureSegmentCapacity(newId + 1);
            AppendSegmentBytes(utf8Span, out int slabIndex, out int slabOffset);

            _segSlabIndices[newId] = slabIndex;
            _segOffsets[newId] = slabOffset;
            _segLengths[newId] = byteLen;
            _segNext[newId] = _segBuckets[bucket];
            _segBuckets[bucket] = newId;
            return newId;
        }

        private int GetOrAddChildNode(int parentId, int segmentId, byte separator, ReadOnlySpan<byte> segmentBytes)
        {
            uint encodedSep = EncodeSeparator(separator);
            int hash = ComputeNodeHash(parentId, segmentId, separator);
            int bucket = hash & (_nodeBuckets.Length - 1);

            for (int id = _nodeBuckets[bucket]; id != -1; id = _nodeNext[id])
            {
                if (_nodeParentIds[id] == parentId
                    && _nodeSegmentIds[id] == segmentId
                    && (_nodeMeta[id] & SepMask) == encodedSep)
                {
                    return id;
                }
            }

            if (_nodeCount + 1 > ((long)_nodeBuckets.Length * 3) >> 2 && _nodeBuckets.Length <= 0x20000000)
            {
                RehashNodes(_nodeBuckets.Length * 2);
                bucket = hash & (_nodeBuckets.Length - 1);
            }

            int newId = _nodeCount++;
            EnsureNodeCapacity(newId + 1);

            int totalLen = GetUtf8Length(parentId) + segmentBytes.Length + (separator != 0 ? 1 : 0);
            uint parentMeta = _nodeMeta[parentId];
            bool isAscii = (parentMeta & MetaFlagAscii) != 0 && IsAsciiSpan(segmentBytes);
            bool hasFbx = (parentMeta & MetaFlagHasFbx) != 0 || SegmentEndsWithFbx(segmentBytes);

            uint packedLen;
            if (totalLen < LengthOverflowSentinel)
            {
                packedLen = (uint)totalLen;
            }
            else
            {
                packedLen = LengthOverflowSentinel;
                (_overflowLengths ??= new Dictionary<int, int>())[newId] = totalLen;
            }

            _nodeParentIds[newId] = parentId;
            _nodeSegmentIds[newId] = segmentId;
            _nodeMeta[newId] = packedLen | encodedSep | (isAscii ? MetaFlagAscii : 0u) | (hasFbx ? MetaFlagHasFbx : 0u);
            _nodeNext[newId] = _nodeBuckets[bucket];
            _nodeBuckets[bucket] = newId;
            _totalLogicalPathBytes += totalLen;
            Volatile.Write(ref _lexRankIndex, null);
            return newId;
        }

        private void AppendSegmentBytes(ReadOnlySpan<byte> utf8Span, out int slabIndex, out int slabOffset)
        {
            int byteLen = utf8Span.Length;
            byte[] activeSlab = _slabs[_activeSlabIndex];
            if (byteLen <= activeSlab.Length - _activeSlabOffset)
            {
                utf8Span.CopyTo(activeSlab.AsSpan(_activeSlabOffset, byteLen));
                slabIndex = _activeSlabIndex;
                slabOffset = _activeSlabOffset;
                _activeSlabOffset += byteLen;
                return;
            }

            if (byteLen > MaxSlabBytes)
            {
                byte[] dedicated = new byte[byteLen];
                utf8Span.CopyTo(dedicated);
                slabIndex = _slabs.Count;
                _slabs.Add(dedicated);
                _totalSlabAllocatedBytes += byteLen;
                slabOffset = 0;
                return;
            }

            int slabSize = Math.Min(MaxSlabBytes, Math.Max(_nextSlabSize, NextPowerOfTwo(byteLen)));
            byte[] nextSlab = new byte[slabSize];
            utf8Span.CopyTo(nextSlab);
            slabIndex = _slabs.Count;
            _slabs.Add(nextSlab);
            _totalSlabAllocatedBytes += slabSize;
            _activeSlabIndex = slabIndex;
            _activeSlabOffset = byteLen;
            slabOffset = 0;

            if (_nextSlabSize < MaxSlabBytes)
            {
                _nextSlabSize = Math.Min(MaxSlabBytes, _nextSlabSize * 4);
            }
        }

        private void EnsureSegmentCapacity(int required)
        {
            if (required <= _segOffsets.Length)
            {
                return;
            }

            int newCap = Math.Max(16, _segOffsets.Length);
            while (newCap < required)
            {
                newCap = newCap > Array.MaxLength / 2 ? required : newCap * 2;
            }

            Array.Resize(ref _segSlabIndices, newCap);
            Array.Resize(ref _segOffsets, newCap);
            Array.Resize(ref _segLengths, newCap);
            Array.Resize(ref _segNext, newCap);
        }

        private void EnsureNodeCapacity(int required)
        {
            if (required <= _nodeParentIds.Length)
            {
                return;
            }

            int newCap = Math.Max(16, _nodeParentIds.Length);
            while (newCap < required)
            {
                newCap = newCap > Array.MaxLength / 2 ? required : newCap * 2;
            }

            Array.Resize(ref _nodeParentIds, newCap);
            Array.Resize(ref _nodeSegmentIds, newCap);
            Array.Resize(ref _nodeMeta, newCap);
            Array.Resize(ref _nodeNext, newCap);
        }

        private void RehashSegments(int newBucketCount)
        {
            int[] newBuckets = new int[newBucketCount];
            Array.Fill(newBuckets, -1);
            int mask = newBucketCount - 1;
            for (int id = 1; id < _segmentCount; id++)
            {
                int hash = ComputeUtf8Hash(GetSegmentUtf8Span(id));
                int bucket = hash & mask;
                _segNext[id] = newBuckets[bucket];
                newBuckets[bucket] = id;
            }

            _segBuckets = newBuckets;
        }

        private void RehashNodes(int newBucketCount)
        {
            int[] newBuckets = new int[newBucketCount];
            Array.Fill(newBuckets, -1);
            int mask = newBucketCount - 1;
            for (int id = 1; id < _nodeCount; id++)
            {
                int hash = ComputeNodeHash(_nodeParentIds[id], _nodeSegmentIds[id], GetNodeSeparator(id));
                int bucket = hash & mask;
                _nodeNext[id] = newBuckets[bucket];
                newBuckets[bucket] = id;
            }

            _nodeBuckets = newBuckets;
        }

        private static bool SegmentEndsWithFbx(ReadOnlySpan<byte> segment)
        {
            if (segment.Length < 4)
            {
                return false;
            }

            return segment[^4] == (byte)'.'
                && (segment[^3] | 0x20) == (byte)'f'
                && (segment[^2] | 0x20) == (byte)'b'
                && (segment[^1] | 0x20) == (byte)'x';
        }

        private static int ComputeNodeHash(int parentId, int segmentId, byte separator)
        {
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)parentId) * 16777619u;
                h = (h ^ (uint)segmentId) * 16777619u;
                h = (h ^ separator) * 16777619u;
                h ^= h >> 16;
                h *= 0x85ebca6bu;
                h ^= h >> 13;
                return (int)(h & 0x7FFFFFFFu);
            }
        }

        private static int ComputeUtf8Hash(ReadOnlySpan<byte> bytes)
        {
            unchecked
            {
                uint hash = 2166136261u;
                ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(bytes);
                for (int i = 0; i < words.Length; i++)
                {
                    hash = (hash ^ words[i]) * 16777619u;
                }

                int tailOffset = words.Length * sizeof(uint);
                for (int i = tailOffset; i < bytes.Length; i++)
                {
                    hash = (hash ^ bytes[i]) * 16777619u;
                }

                hash ^= hash >> 16;
                hash *= 0x85ebca6bu;
                hash ^= hash >> 13;
                return (int)(hash & 0x7FFFFFFFu);
            }
        }

        private static int NextPowerOfTwo(int value)
        {
            int p = 1;
            while (p < value && p < 0x40000000)
            {
                p <<= 1;
            }

            return p;
        }

        private static bool IsAsciiSpan(ReadOnlySpan<byte> bytes) =>
            bytes.IndexOfAnyInRange((byte)0x80, (byte)0xFF) < 0;

        private static byte ToUpperAscii(byte b) =>
            (uint)(b - 'a') <= ('z' - 'a') ? (byte)(b - 32) : b;

        private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> upperPrefix)
        {
            if (haystack.Length < upperPrefix.Length)
            {
                return false;
            }

            for (int i = 0; i < upperPrefix.Length; i++)
            {
                if (ToUpperAscii(haystack[i]) != upperPrefix[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsUtf8PrefixOrdinalIgnoreCase(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> candidate)
        {
            if (prefix.IsEmpty)
            {
                return true;
            }

            if (IsAsciiSpan(prefix) && IsAsciiSpan(candidate))
            {
                if (candidate.Length < prefix.Length)
                {
                    return false;
                }

                for (int i = 0; i < prefix.Length; i++)
                {
                    byte pb = prefix[i];
                    byte cb = candidate[i];
                    if (pb != cb && ToUpperAscii(pb) != ToUpperAscii(cb))
                    {
                        return false;
                    }
                }

                return true;
            }

            char[]? rentedPref = null;
            char[]? rentedCand = null;
            Span<char> prefStack = stackalloc char[256];
            Span<char> candStack = stackalloc char[256];
            Span<char> prefBuf = prefix.Length <= prefStack.Length
                ? prefStack
                : (rentedPref = ArrayPool<char>.Shared.Rent(prefix.Length));
            Span<char> candBuf = candidate.Length <= candStack.Length
                ? candStack
                : (rentedCand = ArrayPool<char>.Shared.Rent(candidate.Length));
            try
            {
                int pw = Encoding.UTF8.GetChars(prefix, prefBuf);
                int cw = Encoding.UTF8.GetChars(candidate, candBuf);
                return candBuf.Slice(0, cw).StartsWith(prefBuf.Slice(0, pw), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (rentedPref != null) ArrayPool<char>.Shared.Return(rentedPref);
                if (rentedCand != null) ArrayPool<char>.Shared.Return(rentedCand);
            }
        }

        private static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> upperNeedle)
        {
            int needleLen = upperNeedle.Length;
            int limit = haystack.Length - needleLen;
            if (limit < 0)
            {
                return false;
            }

            byte firstUpper = upperNeedle[0];
            byte firstLower = (uint)(firstUpper - 'A') <= ('Z' - 'A') ? (byte)(firstUpper + 32) : firstUpper;

            int i = 0;
            while (i <= limit)
            {
                ReadOnlySpan<byte> window = haystack.Slice(i, limit - i + 1);
                int rel = firstUpper == firstLower
                    ? window.IndexOf(firstUpper)
                    : window.IndexOfAny(firstUpper, firstLower);
                if (rel < 0)
                {
                    return false;
                }

                int pos = i + rel;
                bool match = true;
                for (int j = 1; j < needleLen; j++)
                {
                    if (ToUpperAscii(haystack[pos + j]) != upperNeedle[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return true;
                }

                i = pos + 1;
            }

            return false;
        }

        private static bool ContainsUtf16Fallback(
            ReadOnlySpan<byte> first,
            ReadOnlySpan<byte> second,
            ReadOnlySpan<char> needle)
        {
            int maxChars = first.Length + second.Length;
            char[]? rented = null;
            Span<char> charBuf = maxChars <= 512
                ? stackalloc char[512]
                : (rented = ArrayPool<char>.Shared.Rent(maxChars));
            try
            {
                int written = Encoding.UTF8.GetChars(first, charBuf);
                if (!second.IsEmpty)
                {
                    written += Encoding.UTF8.GetChars(second, charBuf.Slice(written));
                }

                return charBuf.Slice(0, written).Contains(needle, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<char>.Shared.Return(rented);
                }
            }
        }

        private static int CompareUtf8OrdinalIgnoreCase(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        {
            int minLen = Math.Min(left.Length, right.Length);
            for (int i = 0; i < minLen; i++)
            {
                byte lb = left[i];
                byte rb = right[i];
                if (lb == rb)
                {
                    continue;
                }

                if (((lb | rb) & 0x80) != 0)
                {
                    return CompareUtf16Fallback(left, ReadOnlySpan<byte>.Empty, right, ReadOnlySpan<byte>.Empty);
                }

                int cmp = ToUpperAscii(lb) - ToUpperAscii(rb);
                if (cmp != 0)
                {
                    return cmp;
                }
            }

            return left.Length.CompareTo(right.Length);
        }

        private static int CompareUtf8TwoPartOrdinalIgnoreCase(
            ReadOnlySpan<byte> leftA,
            ReadOnlySpan<byte> leftB,
            ReadOnlySpan<byte> rightA,
            ReadOnlySpan<byte> rightB)
        {
            int leftSplit = leftA.Length;
            int rightSplit = rightA.Length;
            int leftLen = leftSplit + leftB.Length;
            int rightLen = rightSplit + rightB.Length;
            int minLen = Math.Min(leftLen, rightLen);

            for (int i = 0; i < minLen; i++)
            {
                byte lb = i < leftSplit ? leftA[i] : leftB[i - leftSplit];
                byte rb = i < rightSplit ? rightA[i] : rightB[i - rightSplit];
                if (lb == rb)
                {
                    continue;
                }

                if (((lb | rb) & 0x80) != 0)
                {
                    return CompareUtf16Fallback(leftA, leftB, rightA, rightB);
                }

                int cmp = ToUpperAscii(lb) - ToUpperAscii(rb);
                if (cmp != 0)
                {
                    return cmp;
                }
            }

            return leftLen.CompareTo(rightLen);
        }

        private static int CompareUtf16Fallback(
            ReadOnlySpan<byte> leftA,
            ReadOnlySpan<byte> leftB,
            ReadOnlySpan<byte> rightA,
            ReadOnlySpan<byte> rightB)
        {
            int leftMax = leftA.Length + leftB.Length;
            int rightMax = rightA.Length + rightB.Length;
            char[]? rentedLeft = null;
            char[]? rentedRight = null;
            Span<char> leftStack = stackalloc char[256];
            Span<char> rightStack = stackalloc char[256];
            Span<char> leftBuf = leftMax <= leftStack.Length
                ? leftStack
                : (rentedLeft = ArrayPool<char>.Shared.Rent(leftMax));
            Span<char> rightBuf = rightMax <= rightStack.Length
                ? rightStack
                : (rentedRight = ArrayPool<char>.Shared.Rent(rightMax));
            try
            {
                int leftWritten = Encoding.UTF8.GetChars(leftA, leftBuf);
                if (!leftB.IsEmpty)
                {
                    leftWritten += Encoding.UTF8.GetChars(leftB, leftBuf.Slice(leftWritten));
                }

                int rightWritten = Encoding.UTF8.GetChars(rightA, rightBuf);
                if (!rightB.IsEmpty)
                {
                    rightWritten += Encoding.UTF8.GetChars(rightB, rightBuf.Slice(rightWritten));
                }

                return leftBuf.Slice(0, leftWritten).CompareTo(rightBuf.Slice(0, rightWritten), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (rentedLeft != null)
                {
                    ArrayPool<char>.Shared.Return(rentedLeft);
                }

                if (rentedRight != null)
                {
                    ArrayPool<char>.Shared.Return(rentedRight);
                }
            }
        }
    }
}
