#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Deduplicated per-file origin metadata stored once per file in AssetIndexArena.
    /// </summary>
    public sealed class SourceOriginRecord
    {
        public static readonly SourceOriginRecord Empty = new SourceOriginRecord(
            originId: 0,
            keyOriginId: 0,
            serializedFileName: string.Empty,
            originalPath: string.Empty,
            sourceHash: string.Empty,
            unityVersion: string.Empty,
            uniqueIdFileName: "unknown",
            uniqueIdPrefix: "unknown#");

        public int OriginId { get; }
        public int KeyOriginId { get; }
        public string SerializedFileName { get; }
        public string OriginalPath { get; }
        public string SourceHash { get; }
        public string UnityVersion { get; }
        public string UniqueIdFileName { get; }
        public string UniqueIdPrefix { get; }
        internal byte[] UniqueIdPrefixUtf8 { get; }

        public SourceOriginRecord(
            int originId,
            int keyOriginId,
            string serializedFileName,
            string originalPath,
            string sourceHash,
            string unityVersion,
            string uniqueIdFileName,
            string uniqueIdPrefix)
        {
            OriginId = originId;
            KeyOriginId = keyOriginId;
            SerializedFileName = serializedFileName ?? string.Empty;
            OriginalPath = originalPath ?? string.Empty;
            SourceHash = sourceHash ?? string.Empty;
            UnityVersion = unityVersion ?? string.Empty;
            UniqueIdFileName = string.IsNullOrWhiteSpace(uniqueIdFileName) ? "unknown" : uniqueIdFileName;
            UniqueIdPrefix = uniqueIdPrefix ?? $"{UniqueIdFileName}#{SourceHash}";
            UniqueIdPrefixUtf8 = string.IsNullOrEmpty(UniqueIdPrefix)
                ? Array.Empty<byte>()
                : Encoding.UTF8.GetBytes(UniqueIdPrefix);
        }
    }

    public readonly struct CompactArenaRecord
    {
        public int Index { get; }
        public int OriginId { get; }
        public long PathId { get; }
        public long ByteStart { get; }
        public long ByteSize { get; }
        public ClassIDType ClassId { get; }
        public int NameId { get; }
        public int ContainerDirId { get; }
        public int ContainerLeafId { get; }

        public CompactArenaRecord(
            int index,
            int originId,
            long pathId,
            long byteStart,
            long byteSize,
            ClassIDType classId,
            int nameId,
            int containerDirId,
            int containerLeafId)
        {
            Index = index;
            OriginId = originId;
            PathId = pathId;
            ByteStart = byteStart;
            ByteSize = byteSize;
            ClassId = classId;
            NameId = nameId;
            ContainerDirId = containerDirId;
            ContainerLeafId = containerLeafId;
        }
    }

    /// <summary>
    /// Aggregated per-origin scene discovery statistics computed directly from <see cref="AssetIndexArena"/>
    /// primitive columns without allocating <see cref="AssetHandle"/> instances.
    /// </summary>
    public readonly struct ArenaOriginSceneStats
    {
        public string SerializedFileName { get; }
        public string OriginalPath { get; }
        public int GameObjectCount { get; }
        public int RendererCount { get; }
        public bool HasRenderSettings { get; }
        public bool HasSceneAsset { get; }
        public bool HasBuildSettings { get; }
        public string BestGameObjectName { get; }
        public int BestGameObjectScore { get; }
        public ulong BestGameObjectPathRank { get; }

        internal static bool IsGeometryRenderer(ClassIDType type) =>
            type is ClassIDType.MeshRenderer or ClassIDType.SkinnedMeshRenderer
                or ClassIDType.SpriteRenderer or ClassIDType.ParticleSystemRenderer
                or ClassIDType.Terrain;

        internal static bool TryPromoteName(long pathId, int score, ref int bestScore, ref ulong bestPathRank)
        {
            if (score <= 0)
            {
                return false;
            }

            // Unity assigns small positive PathIDs to authored objects. Nested prefabs often use signed hashes.
            ulong rank = pathId == 0 ? ulong.MaxValue : pathId > 0 ? (ulong)pathId : ulong.MaxValue - 1UL;
            int candidate = rank < 1_000_000UL ? score + 20 : score;
            if (candidate < bestScore || (candidate == bestScore && rank >= bestPathRank))
            {
                return false;
            }

            bestScore = candidate;
            bestPathRank = rank;
            return true;
        }

        public ArenaOriginSceneStats(
            string serializedFileName,
            string originalPath,
            int gameObjectCount,
            int rendererCount,
            bool hasRenderSettings,
            bool hasSceneAsset,
            bool hasBuildSettings,
            string bestGameObjectName,
            int bestGameObjectScore,
            ulong bestGameObjectPathRank)
        {
            SerializedFileName = serializedFileName;
            OriginalPath = originalPath;
            GameObjectCount = gameObjectCount;
            RendererCount = rendererCount;
            HasRenderSettings = hasRenderSettings;
            HasSceneAsset = hasSceneAsset;
            HasBuildSettings = hasBuildSettings;
            BestGameObjectName = bestGameObjectName;
            BestGameObjectScore = bestGameObjectScore;
            BestGameObjectPathRank = bestGameObjectPathRank;
        }
    }

    /// <summary>
    /// Immutable column snapshot captured under <see cref="AssetIndexArena"/>'s lock
    /// so sorting can execute entirely lock-free outside the arena monitor.
    /// </summary>
    public sealed class ArenaSortSnapshot
    {
        public int Count { get; }
        public long MutationVersion { get; }
        public long[]? PathIds { get; }
        public long[]? ByteSizes { get; }
        public int[]? ClassIds { get; }
        public bool[]? FbxFlags { get; }
        public int[]? NameIds { get; }
        public int[]? NameLexRanks { get; }
        public int[]? ContainerDirIds { get; }
        public int[]? ContainerLeafIds { get; }
        public int[]? ContainerDirRanks { get; }
        public int[]? ContainerPrefixRangeEnds { get; }
        public int[]? ContainerLeafRanks { get; }
        public int[]? OriginIds { get; }
        public string[]? OriginFileNames { get; }
        public string[]? OriginPaths { get; }

        public ArenaSortSnapshot(
            int count,
            long mutationVersion,
            long[]? pathIds,
            long[]? byteSizes,
            int[]? classIds,
            bool[]? fbxFlags,
            int[]? nameIds,
            int[]? nameLexRanks,
            int[]? containerDirIds,
            int[]? containerLeafIds,
            int[]? containerDirRanks,
            int[]? containerPrefixRangeEnds,
            int[]? containerLeafRanks,
            int[]? originIds,
            string[]? originFileNames,
            string[]? originPaths)
        {
            Count = count;
            MutationVersion = mutationVersion;
            PathIds = pathIds;
            ByteSizes = byteSizes;
            ClassIds = classIds;
            FbxFlags = fbxFlags;
            NameIds = nameIds;
            NameLexRanks = nameLexRanks;
            ContainerDirIds = containerDirIds;
            ContainerLeafIds = containerLeafIds;
            ContainerDirRanks = containerDirRanks;
            ContainerPrefixRangeEnds = containerPrefixRangeEnds;
            ContainerLeafRanks = containerLeafRanks;
            OriginIds = originIds;
            OriginFileNames = originFileNames;
            OriginPaths = originPaths;
        }
    }

    /// <summary>
    /// Struct-of-Arrays (SoA) columnar arena for indexed assets with origin deduplication
    /// and a packed UTF-8 byte-slab string pool (directory prefix + leaf splitting).
    /// Eliminates per-asset managed object and string overhead in Gen2 while keeping O(1) lookups.
    /// </summary>
    public sealed class AssetIndexArena
    {
        private const int DefaultInitialCapacity = 256;

        private readonly object _syncRoot = new object();

        // Parallel primitive SoA columns
        private int[] _originIds;
        private long[] _pathIds;
        private long[] _byteStarts;
        private long[] _byteSizes;
        private int[] _classIds;
        private int[] _nameIds;
        private int[] _containerDirIds;
        private int[] _containerLeafIds;
        private byte[]? _containerPriorities;
        private int _count;
        private int _generation;
        private long _mutationVersion;
        private long _seqlockSequence;

        // Lazy secondary indexes (null until queried, invalidated on relevant mutations)
        private int[]? _pathIdBuckets;
        private int[]? _pathIdNext;
        private Dictionary<ClassIDType, int[]>? _indicesByClass;

        private sealed class PathIdIndexSnapshot
        {
            public readonly long MutationVersion;
            public readonly int Count;
            public readonly int[] Buckets;
            public readonly int[] Next;
            public readonly long[] PathIds;

            public PathIdIndexSnapshot(long mutationVersion, int count, int[] buckets, int[] next, long[] pathIds)
            {
                MutationVersion = mutationVersion;
                Count = count;
                Buckets = buckets;
                Next = next;
                PathIds = pathIds;
            }
        }

        private sealed class ClassIndexSnapshot
        {
            public readonly long MutationVersion;
            public readonly Dictionary<ClassIDType, int[]> Map;

            public ClassIndexSnapshot(long mutationVersion, Dictionary<ClassIDType, int[]> map)
            {
                MutationVersion = mutationVersion;
                Map = map;
            }
        }

        private sealed class ArenaReadSnapshot
        {
            public readonly int Count;
            public readonly int Generation;
            public readonly long MutationVersion;
            public readonly long SeqlockSequence;
            public readonly int OriginCount;
            public readonly int InternedStringCount;
            public readonly int UniqueContainerSegmentCount;
            public readonly int UniqueContainerDirectoryCount;
            public readonly bool HasPerIndexSourceFileOverrides;
            public readonly int[] OriginIds;
            public readonly long[] PathIds;
            public readonly long[] ByteStarts;
            public readonly long[] ByteSizes;
            public readonly int[] ClassIds;
            public readonly int[] NameIds;
            public readonly int[] ContainerDirIds;
            public readonly int[] ContainerLeafIds;
            public readonly SourceOriginRecord[] Origins;
            public readonly Utf8StringPool.StringPoolReadSnapshot StringPool;
            public readonly CompactPathSegmentTable.ReadSnapshot ContainerPaths;

            public ArenaReadSnapshot(
                int count,
                int generation,
                long mutationVersion,
                long seqlockSequence,
                int internedStringCount,
                int uniqueContainerSegmentCount,
                int uniqueContainerDirectoryCount,
                bool hasPerIndexSourceFileOverrides,
                int[] originIds,
                long[] pathIds,
                long[] byteStarts,
                long[] byteSizes,
                int[] classIds,
                int[] nameIds,
                int[] containerDirIds,
                int[] containerLeafIds,
                SourceOriginRecord[] origins,
                Utf8StringPool.StringPoolReadSnapshot stringPool,
                CompactPathSegmentTable.ReadSnapshot containerPaths)
            {
                Count = count;
                Generation = generation;
                MutationVersion = mutationVersion;
                SeqlockSequence = seqlockSequence;
                OriginCount = origins.Length - 1;
                InternedStringCount = internedStringCount;
                UniqueContainerSegmentCount = uniqueContainerSegmentCount;
                UniqueContainerDirectoryCount = uniqueContainerDirectoryCount;
                HasPerIndexSourceFileOverrides = hasPerIndexSourceFileOverrides;
                OriginIds = originIds;
                PathIds = pathIds;
                ByteStarts = byteStarts;
                ByteSizes = byteSizes;
                ClassIds = classIds;
                NameIds = nameIds;
                ContainerDirIds = containerDirIds;
                ContainerLeafIds = containerLeafIds;
                Origins = origins;
                StringPool = stringPool;
                ContainerPaths = containerPaths;
            }
        }

        private ArenaReadSnapshot _publishedSnapshot = null!;
        private SourceOriginRecord[] _originsSnapshot = null!;
        private PathIdIndexSnapshot? _publishedPathIdIndex;
        private ClassIndexSnapshot? _publishedClassIndex;
        private int _writeBatchDepth;
        private bool _snapshotDirtyInBatch;
        private int _seqlockDepth;
        private bool _seqlockLogicalMutationPending;

        private static ulong[]? s_asciiFoldableNonAsciiBitmap;

        // Interned origin tables
        private readonly List<SourceOriginRecord> _origins;
        private readonly Dictionary<string, int> _keyOriginIdByPrefix;
        private readonly Dictionary<(string SerializedFileName, string OriginalPath, string SourceHash, string UnityVersion, string UniqueIdFileName), int> _originIdByTuple;
        private SourceOriginRecord _lastOrigin = SourceOriginRecord.Empty;

        // Packed UTF-8 string pool for asset names and container leaves, plus segment-shared path DAG for container directories
        private readonly Utf8StringPool _stringPool;
        private readonly CompactPathSegmentTable _containerPathTable;

        // Compact 12-byte key -> arenaIndex lookup
        private readonly Dictionary<AssetHandleKey, int> _indexByKey;

        // OriginId -> arenaIndices & SerializedFileName -> OriginIds for O(1) GetHandlesForFile
        private readonly List<List<int>> _indicesByOriginId;
        private readonly Dictionary<string, List<int>> _originIdsByFileName;

        // Zero-allocation primitive int ring-buffer for pending indices
        private int[] _pendingQueue;
        private int _pendingHead;
        private int _pendingTail;
        private int _pendingCount;

        // Sparse runtime attachments (null until needed; 0 bytes when unused)
        private Dictionary<int, SerializedFile>? _sourceFileByOriginId;
        private Dictionary<int, SerializedFile?>? _sourceFilesByIndex;
        private Dictionary<int, Object>? _realObjectsByIndex;
        private Dictionary<int, object>? _tagsByIndex;
        private Dictionary<int, string>? _customUniqueIdsByIndex;
        private Dictionary<string, int>? _indexByCustomUniqueId;

        public AssetIndexArena(int initialCapacity = DefaultInitialCapacity)
        {
            int cap = Math.Max(16, initialCapacity);
            _originIds = new int[cap];
            _pathIds = new long[cap];
            _byteStarts = new long[cap];
            _byteSizes = new long[cap];
            _classIds = new int[cap];
            _nameIds = new int[cap];
            _containerDirIds = new int[cap];
            _containerLeafIds = new int[cap];
            _containerPriorities = null;

            _origins = new List<SourceOriginRecord>(32) { SourceOriginRecord.Empty };
            _keyOriginIdByPrefix = new Dictionary<string, int>(32, StringComparer.Ordinal);
            _originIdByTuple = new Dictionary<(string, string, string, string, string), int>(32);

            int initialByteCap = (int)Math.Min(4L * 1024 * 1024, Math.Max(1024L, (long)cap * 24L));
            _stringPool = new Utf8StringPool(initialStringCapacity: Math.Max(64, cap), initialByteCapacity: initialByteCap);
            _containerPathTable = new CompactPathSegmentTable();
            _indexByKey = new Dictionary<AssetHandleKey, int>(cap);
            _indicesByOriginId = new List<List<int>>(32) { new List<int>(0) };
            _originIdsByFileName = new Dictionary<string, List<int>>(32, StringComparer.OrdinalIgnoreCase);

            _pendingQueue = new int[cap];
            _originsSnapshot = _origins.ToArray();
            PublishReadSnapshotUnlocked();
        }

        /// <summary>
        /// Normalizes Unity serialized file names (stripping any leading <c>archive:/.../</c> prefix,
        /// extracting the file name leaf, and canonicalizing lowercase <c>cab-</c> prefixes to <c>CAB-</c>)
        /// so external references match indexed bundle entries across Unity versions.
        /// </summary>
        public static string NormalizeSerializedFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return string.Empty;
            }

            string normalized = fileName.Trim().Replace('\\', '/');
            if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring("archive:/".Length);
            }

            normalized = normalized.TrimEnd('/');
            int lastSlash = normalized.LastIndexOf('/');
            if (lastSlash >= 0 && lastSlash + 1 < normalized.Length)
            {
                normalized = normalized.Substring(lastSlash + 1);
            }

            if (normalized.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
                && !normalized.StartsWith("CAB-", StringComparison.Ordinal))
            {
                normalized = string.Concat("CAB-", normalized.AsSpan(4));
            }

            return normalized;
        }

        public int Count => Volatile.Read(ref _publishedSnapshot).Count;

        public int OriginCount => Volatile.Read(ref _publishedSnapshot).OriginCount;

        public int InternedStringCount => Volatile.Read(ref _publishedSnapshot).InternedStringCount;

        public int UniqueContainerSegmentCount => Volatile.Read(ref _publishedSnapshot).UniqueContainerSegmentCount;

        public int UniqueContainerDirectoryCount => Volatile.Read(ref _publishedSnapshot).UniqueContainerDirectoryCount;

        public long MutationVersion => Interlocked.Read(ref _mutationVersion);

        public bool HasPerIndexSourceFileOverrides => Volatile.Read(ref _publishedSnapshot).HasPerIndexSourceFileOverrides;

        public static bool CanNeedleMatchPureAscii(ReadOnlySpan<char> needle)
        {
            for (int i = 0; i < needle.Length; i++)
            {
                char c = needle[i];
                if (c < 0x80)
                {
                    continue;
                }

                if (!CanNonAsciiCharMatchAscii(c))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool CanNonAsciiCharMatchAscii(char c)
        {
            ulong[]? bitmap = Volatile.Read(ref s_asciiFoldableNonAsciiBitmap);
            if (bitmap == null)
            {
                ulong[] built = BuildAsciiFoldableNonAsciiBitmap();
                bitmap = Interlocked.CompareExchange(ref s_asciiFoldableNonAsciiBitmap, built, null) ?? built;
            }

            int code = c;
            return (bitmap[code >> 6] & (1UL << (code & 63))) != 0;
        }

        private static ulong[] BuildAsciiFoldableNonAsciiBitmap()
        {
            ulong[] bitmap = new ulong[1024];
            for (int code = 0x80; code <= 0xFFFF; code++)
            {
                char c = (char)code;
                if (char.IsSurrogate(c))
                {
                    continue;
                }

                if (MatchesAnyAsciiOrdinalIgnoreCase(c))
                {
                    bitmap[code >> 6] |= 1UL << (code & 63);
                }
            }

            return bitmap;
        }

        private static bool MatchesAnyAsciiOrdinalIgnoreCase(char c)
        {
            ReadOnlySpan<char> cSpan = MemoryMarshal.CreateReadOnlySpan(ref c, 1);
            char upper = char.ToUpperInvariant(c);
            if (upper < 0x80 && cSpan.Equals(MemoryMarshal.CreateReadOnlySpan(ref upper, 1), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            char lower = char.ToLowerInvariant(c);
            if (lower < 0x80 && cSpan.Equals(MemoryMarshal.CreateReadOnlySpan(ref lower, 1), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            for (char a = 'A'; a <= 'Z'; a++)
            {
                char candidate = a;
                if (cSpan.Equals(MemoryMarshal.CreateReadOnlySpan(ref candidate, 1), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public int[] GetIndicesByPathIdSnapshot(long pathId)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if (snap.Count == 0)
            {
                return Array.Empty<int>();
            }

            PathIdIndexSnapshot? pathIdIndex = Volatile.Read(ref _publishedPathIdIndex);
            long s1 = Volatile.Read(ref _seqlockSequence);
            if ((s1 & 1) == 0
                && s1 == snap.SeqlockSequence
                && pathIdIndex != null
                && pathIdIndex.MutationVersion == snap.MutationVersion
                && pathIdIndex.Count == snap.Count
                && pathIdIndex.Buckets.Length > 0)
            {
                return LookupPathIdIndices(pathIdIndex.Buckets, pathIdIndex.Next, pathIdIndex.PathIds, pathId);
            }

            lock (_syncRoot)
            {
                if (_count == 0)
                {
                    return Array.Empty<int>();
                }

                if (_pathIdBuckets == null || _pathIdBuckets.Length == 0 || _pathIdNext == null || _pathIdNext.Length != _count)
                {
                    BuildPathIdIndexUnlocked();
                }

                return LookupPathIdIndices(_pathIdBuckets!, _pathIdNext!, _pathIds, pathId);
            }
        }

        private static int[] LookupPathIdIndices(int[] buckets, int[] next, long[] pathIds, long pathId)
        {
            int mask = buckets.Length - 1;
            int bucket = HashPathId(pathId) & mask;
            int firstMatch = -1;
            int matchCount = 0;

            for (int i = buckets[bucket]; i != -1; i = next[i])
            {
                if (pathIds[i] == pathId)
                {
                    if (matchCount == 0)
                    {
                        firstMatch = i;
                    }

                    matchCount++;
                }
            }

            if (matchCount == 0)
            {
                return Array.Empty<int>();
            }

            if (matchCount == 1)
            {
                return new[] { firstMatch };
            }

            int[] result = new int[matchCount];
            int write = 0;
            for (int i = firstMatch; i != -1; i = next[i])
            {
                if (pathIds[i] == pathId)
                {
                    result[write++] = i;
                }
            }

            return result;
        }

        public int[] GetIndicesForClassSnapshot(ClassIDType type)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if (snap.Count == 0)
            {
                return Array.Empty<int>();
            }

            ClassIndexSnapshot? classIdx = Volatile.Read(ref _publishedClassIndex);
            long s1 = Volatile.Read(ref _seqlockSequence);
            if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence && classIdx != null && classIdx.MutationVersion == snap.MutationVersion)
            {
                return classIdx.Map.TryGetValue(type, out int[]? bucket) && bucket.Length > 0
                    ? (int[])bucket.Clone()
                    : Array.Empty<int>();
            }

            lock (_syncRoot)
            {
                return GetIndicesForClassUnlocked(type);
            }
        }

        public int[] GetIndicesForClassesSnapshot(IReadOnlyCollection<ClassIDType> types)
        {
            ArgumentNullException.ThrowIfNull(types);
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if (snap.Count == 0 || types.Count == 0)
            {
                return Array.Empty<int>();
            }

            ClassIndexSnapshot? classIdx = Volatile.Read(ref _publishedClassIndex);
            long s1 = Volatile.Read(ref _seqlockSequence);
            if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence && classIdx != null && classIdx.MutationVersion == snap.MutationVersion)
            {
                return GetIndicesForClassesFromMap(classIdx.Map, types);
            }

            lock (_syncRoot)
            {
                return GetIndicesForClassesUnlocked(types);
            }
        }

        public bool[] BuildContainerDirMatchMask(ReadOnlySpan<char> needle)
        {
            lock (_syncRoot)
            {
                return _containerPathTable.BuildDirMatchMask(needle);
            }
        }

        public bool[] BuildContainerDirMatchMask(ReadOnlySpan<char> needle, out int dirCount)
        {
            lock (_syncRoot)
            {
                return _containerPathTable.BuildDirMatchMask(needle, out dirCount);
            }
        }

        public bool[] BuildContainerDirMatchMaskNormalized(ReadOnlySpan<char> needle)
        {
            lock (_syncRoot)
            {
                return _containerPathTable.BuildDirMatchMaskNormalized(needle);
            }
        }

        public bool[] BuildContainerDirMatchMaskNormalized(ReadOnlySpan<char> needle, out int dirCount)
        {
            lock (_syncRoot)
            {
                return _containerPathTable.BuildDirMatchMaskNormalized(needle, out dirCount);
            }
        }

        public int[] GetNameLexRanksSnapshot()
        {
            lock (_syncRoot)
            {
                return _stringPool.GetLexRanksSnapshot();
            }
        }

        public (int[] DirRanks, int[] PrefixRangeEnds, int[] LeafRanks) GetContainerLexRanksSnapshot()
        {
            lock (_syncRoot)
            {
                var (dirRanks, prefixRangeEnds) = _containerPathTable.GetLexRankIndexSnapshot();
                int[] leafRanks = _stringPool.GetLeafLexRanksSnapshot();
                return (dirRanks, prefixRangeEnds, leafRanks);
            }
        }

        public int CompareContainerIdsOrdinalIgnoreCase(int leftDirId, int leftLeafId, int rightDirId, int rightLeafId)
        {
            lock (_syncRoot)
            {
                return _containerPathTable.CompareTwoPartOrdinalIgnoreCase(
                    leftDirId,
                    _stringPool.GetValidUtf8Span(leftLeafId),
                    rightDirId,
                    _stringPool.GetValidUtf8Span(rightLeafId));
            }
        }

        public ArenaSortSnapshot CaptureSortSnapshot(
            ReadOnlySpan<int> indices,
            bool needPathIds = false,
            bool needSizes = false,
            bool needTypes = false,
            bool needFbxFlags = false,
            bool needNameIds = false,
            bool needNameRanks = false,
            bool needContainerIds = false,
            bool needContainerRanks = false,
            bool needOriginIds = false)
        {
            if (!needFbxFlags && !needNameRanks && !needContainerRanks)
            {
                ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
                long s1 = Volatile.Read(ref _seqlockSequence);
                if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence)
                {
                    Thread.MemoryBarrier();
                    int len = indices.Length;
                    int count = snap.Count;
                    long[]? pathIds = needPathIds ? (len == 0 ? Array.Empty<long>() : new long[len]) : null;
                    long[]? byteSizes = needSizes ? (len == 0 ? Array.Empty<long>() : new long[len]) : null;
                    int[]? classIds = needTypes ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                    int[]? nameIds = needNameIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                    int[]? containerDirIds = needContainerIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                    int[]? containerLeafIds = needContainerIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                    int[]? originIds = needOriginIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                    bool fallbackToLock = false;

                    for (int i = 0; i < len; i++)
                    {
                        int idx = indices[i];
                        if ((uint)idx >= (uint)count)
                        {
                            fallbackToLock = true;
                            break;
                        }

                        if (pathIds != null) pathIds[i] = snap.PathIds[idx];
                        if (byteSizes != null) byteSizes[i] = snap.ByteSizes[idx];
                        if (classIds != null) classIds[i] = snap.ClassIds[idx];
                        if (nameIds != null) nameIds[i] = snap.NameIds[idx];
                        if (containerDirIds != null)
                        {
                            containerDirIds[i] = snap.ContainerDirIds[idx];
                            containerLeafIds![i] = snap.ContainerLeafIds[idx];
                        }
                        if (originIds != null)
                        {
                            int oid = snap.OriginIds[idx];
                            if ((uint)oid >= (uint)snap.Origins.Length)
                            {
                                fallbackToLock = true;
                                break;
                            }
                            originIds[i] = oid;
                        }
                    }

                    Thread.MemoryBarrier();
                    if (!fallbackToLock && Volatile.Read(ref _seqlockSequence) == s1)
                    {
                        string[]? originFileNames = null;
                        string[]? originPaths = null;
                        if (needOriginIds)
                        {
                            SourceOriginRecord[] origins = snap.Origins;
                            int originTotal = origins.Length;
                            originFileNames = new string[originTotal];
                            originPaths = new string[originTotal];
                            for (int o = 0; o < originTotal; o++)
                            {
                                SourceOriginRecord rec = origins[o];
                                originFileNames[o] = rec.SerializedFileName;
                                originPaths[o] = rec.OriginalPath;
                            }
                        }

                        return new ArenaSortSnapshot(
                            len,
                            snap.MutationVersion,
                            pathIds,
                            byteSizes,
                            classIds,
                            null,
                            nameIds,
                            null,
                            containerDirIds,
                            containerLeafIds,
                            null,
                            null,
                            null,
                            originIds,
                            originFileNames,
                            originPaths);
                    }
                }
            }

            lock (_syncRoot)
            {
                int len = indices.Length;
                long[]? pathIds = needPathIds ? (len == 0 ? Array.Empty<long>() : new long[len]) : null;
                long[]? byteSizes = needSizes ? (len == 0 ? Array.Empty<long>() : new long[len]) : null;
                int[]? classIds = needTypes ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                bool[]? fbxFlags = needFbxFlags ? (len == 0 ? Array.Empty<bool>() : new bool[len]) : null;
                int[]? nameIds = needNameIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                int[]? containerDirIds = needContainerIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                int[]? containerLeafIds = needContainerIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;
                int[]? originIds = needOriginIds ? (len == 0 ? Array.Empty<int>() : new int[len]) : null;

                for (int i = 0; i < len; i++)
                {
                    int idx = indices[i];
                    ValidateIndexUnlocked(idx);
                    if (pathIds != null) pathIds[i] = _pathIds[idx];
                    if (byteSizes != null) byteSizes[i] = _byteSizes[idx];
                    if (classIds != null) classIds[i] = _classIds[idx];
                    if (fbxFlags != null)
                    {
                        fbxFlags[i] = _containerPathTable.HasFbxSegment(_containerDirIds[idx])
                            || _stringPool.ContainerContainsFbxSegment(0, _containerLeafIds[idx]);
                    }
                    if (nameIds != null) nameIds[i] = _nameIds[idx];
                    if (containerDirIds != null)
                    {
                        containerDirIds[i] = _containerDirIds[idx];
                        containerLeafIds![i] = _containerLeafIds[idx];
                    }
                    if (originIds != null) originIds[i] = _originIds[idx];
                }

                int[]? nameLexRanks = needNameRanks ? _stringPool.GetLexRanksSnapshot() : null;
                int[]? containerDirRanks = null;
                int[]? containerPrefixRangeEnds = null;
                int[]? containerLeafRanks = null;
                if (needContainerRanks)
                {
                    (containerDirRanks, containerPrefixRangeEnds) = _containerPathTable.GetLexRankIndexSnapshot();
                    containerLeafRanks = _stringPool.GetLeafLexRanksSnapshot();
                }

                string[]? originFileNames = null;
                string[]? originPaths = null;
                if (needOriginIds)
                {
                    int originTotal = _origins.Count;
                    originFileNames = new string[originTotal];
                    originPaths = new string[originTotal];
                    for (int o = 0; o < originTotal; o++)
                    {
                        SourceOriginRecord rec = _origins[o];
                        originFileNames[o] = rec.SerializedFileName;
                        originPaths[o] = rec.OriginalPath;
                    }
                }

                return new ArenaSortSnapshot(
                    len,
                    _mutationVersion,
                    pathIds,
                    byteSizes,
                    classIds,
                    fbxFlags,
                    nameIds,
                    nameLexRanks,
                    containerDirIds,
                    containerLeafIds,
                    containerDirRanks,
                    containerPrefixRangeEnds,
                    containerLeafRanks,
                    originIds,
                    originFileNames,
                    originPaths);
            }
        }

        internal int Generation => Volatile.Read(ref _publishedSnapshot).Generation;

        public int AddHandle(AssetHandle handle)
        {
            if (handle == null || !handle.HasUniqueId)
            {
                return -1;
            }

            lock (_syncRoot)
            {
                if (handle.IsBoundTo(this, _generation, out int boundIndex))
                {
                    EnqueuePendingUnlocked(boundIndex);
                    return boundIndex;
                }

                string serializedFileName = handle.SerializedFileName;
                string originalPath = handle.OriginalPath;
                string unityVersion = handle.UnityVersion;
                long pathId = handle.PathID;
                long byteStart = handle.ByteStart;
                long byteSize = handle.ByteSize;
                ClassIDType type = handle.Type;
                string name = handle.Name;
                string container = handle.Container;
                SerializedFile? sourceFile = handle.SourceFile;
                Object? realObject = handle.RealObject;
                object? tag = handle.Tag;

                int index;
                if (handle.TryGetCanonicalIdentity(out AssetHandleOrigin handleOrigin, out long uniqueIdPathId))
                {
                    SourceOriginRecord origin = GetOrAddOriginUnlocked(
                        serializedFileName,
                        originalPath,
                        handleOrigin.SourceHash,
                        unityVersion,
                        handleOrigin.UniqueIdFileName,
                        handleOrigin.UniqueIdPrefix);

                    string? customUid = uniqueIdPathId != pathId ? handle.UniqueID : null;
                    var key = new AssetHandleKey(origin.KeyOriginId, uniqueIdPathId);
                    index = UpsertRecordUnlocked(
                        key,
                        origin,
                        pathId,
                        byteStart,
                        byteSize,
                        type,
                        _stringPool.GetOrAdd(name.AsSpan()),
                        container.AsSpan(),
                        sourceFile,
                        realObject,
                        tag,
                        customUid);
                }
                else
                {
                    string rawUniqueId = handle.UniqueID;
                    if (string.IsNullOrEmpty(rawUniqueId))
                    {
                        return -1;
                    }

                    index = UpsertCustomOrParsedUniqueIdUnlocked(
                        rawUniqueId,
                        serializedFileName,
                        originalPath,
                        unityVersion,
                        pathId,
                        byteStart,
                        byteSize,
                        type,
                        name.AsSpan(),
                        container.AsSpan(),
                        sourceFile,
                        realObject,
                        tag);
                }

                handle.BindToArena(this, index, _generation);
                return index;
            }
        }

        public int AddRecord(
            string? serializedFileName,
            string? originalPath,
            long pathId,
            string? name,
            ClassIDType type,
            string? container = null,
            long byteStart = 0,
            long byteSize = 0,
            string? sourceHash = null,
            string? unityVersion = null,
            SerializedFile? sourceFile = null,
            Object? realObject = null,
            object? tag = null,
            string? customUniqueId = null)
        {
            string normFile = serializedFileName ?? string.Empty;
            string normPath = originalPath ?? string.Empty;
            string normVersion = unityVersion ?? string.Empty;
            string normName = name ?? string.Empty;
            string normContainer = container ?? string.Empty;

            lock (_syncRoot)
            {
                if (!string.IsNullOrEmpty(customUniqueId))
                {
                    return UpsertCustomOrParsedUniqueIdUnlocked(
                        customUniqueId,
                        normFile,
                        normPath,
                        normVersion,
                        pathId,
                        byteStart,
                        byteSize,
                        type,
                        normName.AsSpan(),
                        normContainer.AsSpan(),
                        sourceFile,
                        realObject,
                        tag);
                }

                string effectiveHash = string.IsNullOrEmpty(sourceHash)
                    ? AssetHandle.BuildSourceHash(normFile, normPath)
                    : sourceHash;
                string uniqueIdFileName = string.IsNullOrWhiteSpace(normFile) ? "unknown" : normFile;

                SourceOriginRecord origin = GetOrAddOriginUnlocked(
                    normFile,
                    normPath,
                    effectiveHash,
                    normVersion,
                    uniqueIdFileName,
                    uniqueIdPrefix: null);

                var key = new AssetHandleKey(origin.KeyOriginId, pathId);
                return UpsertRecordUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    _stringPool.GetOrAdd(normName.AsSpan()),
                    normContainer.AsSpan(),
                    sourceFile,
                    realObject,
                    tag,
                    customUniqueId: null);
            }
        }

        public int CountByClass(ClassIDType classId)
        {
            int target = (int)classId;
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            int count = snap.Count;
            if (count == 0)
            {
                return 0;
            }

            long s1 = Volatile.Read(ref _seqlockSequence);
            if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence)
            {
                ClassIndexSnapshot? classIdx = Volatile.Read(ref _publishedClassIndex);
                if (classIdx != null && classIdx.MutationVersion == snap.MutationVersion)
                {
                    return classIdx.Map.TryGetValue(classId, out int[]? bucket) ? bucket.Length : 0;
                }

                Thread.MemoryBarrier();
                int total = 0;
                int[] classIds = snap.ClassIds;
                for (int i = 0; i < count; i++)
                {
                    if (Volatile.Read(ref classIds[i]) == target)
                    {
                        total++;
                    }
                }

                Thread.MemoryBarrier();
                if (Volatile.Read(ref _seqlockSequence) == s1)
                {
                    return total;
                }
            }

            lock (_syncRoot)
            {
                if (_indicesByClass != null)
                {
                    return _indicesByClass.TryGetValue(classId, out int[]? bucket) ? bucket.Length : 0;
                }

                int total = 0;
                int lockedCount = _count;
                int[] classIds = _classIds;
                for (int i = 0; i < lockedCount; i++)
                {
                    if (classIds[i] == target)
                    {
                        total++;
                    }
                }

                return total;
            }
        }

        public Dictionary<ClassIDType, int> CountAllClasses()
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            int count = snap.Count;
            if (count == 0)
            {
                return new Dictionary<ClassIDType, int>();
            }

            long s1 = Volatile.Read(ref _seqlockSequence);
            if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence)
            {
                ClassIndexSnapshot? classIdx = Volatile.Read(ref _publishedClassIndex);
                if (classIdx != null && classIdx.MutationVersion == snap.MutationVersion)
                {
                    var indexedCounts = new Dictionary<ClassIDType, int>(classIdx.Map.Count);
                    foreach (var kvp in classIdx.Map)
                    {
                        indexedCounts[kvp.Key] = kvp.Value.Length;
                    }

                    return indexedCounts;
                }

                Thread.MemoryBarrier();
                var counts = new Dictionary<ClassIDType, int>();
                int[] classIds = snap.ClassIds;
                for (int i = 0; i < count; i++)
                {
                    var type = (ClassIDType)Volatile.Read(ref classIds[i]);
                    CollectionsMarshal.GetValueRefOrAddDefault(counts, type, out _)++;
                }

                Thread.MemoryBarrier();
                if (Volatile.Read(ref _seqlockSequence) == s1)
                {
                    return counts;
                }
            }

            lock (_syncRoot)
            {
                if (_indicesByClass != null)
                {
                    var indexedCounts = new Dictionary<ClassIDType, int>(_indicesByClass.Count);
                    foreach (var kvp in _indicesByClass)
                    {
                        indexedCounts[kvp.Key] = kvp.Value.Length;
                    }

                    return indexedCounts;
                }

                var counts = new Dictionary<ClassIDType, int>();
                int lockedCount = _count;
                int[] classIds = _classIds;
                for (int i = 0; i < lockedCount; i++)
                {
                    var type = (ClassIDType)classIds[i];
                    CollectionsMarshal.GetValueRefOrAddDefault(counts, type, out _)++;
                }

                return counts;
            }
        }

        public bool TryGetHandleByKey(AssetHandleKey key, out AssetHandle? handle)
        {
            lock (_syncRoot)
            {
                if (_indexByKey.TryGetValue(key, out int index))
                {
                    handle = new AssetHandle(this, index, _generation);
                    return true;
                }

                handle = null;
                return false;
            }
        }

        public int AddCanonicalRecordUtf8(
            string? serializedFileName,
            string? originalPath,
            long pathId,
            ReadOnlySpan<byte> utf8Name,
            ClassIDType type,
            ReadOnlySpan<byte> utf8Container = default,
            long byteStart = 0,
            long byteSize = 0,
            string? sourceHash = null,
            string? unityVersion = null,
            SerializedFile? sourceFile = null,
            string? customUniqueId = null)
        {
            string normFile = serializedFileName ?? string.Empty;
            string normPath = originalPath ?? string.Empty;
            string normVersion = unityVersion ?? string.Empty;

            lock (_syncRoot)
            {
                if (!string.IsNullOrEmpty(customUniqueId))
                {
                    return UpsertCustomOrParsedUniqueIdUtf8Unlocked(
                        customUniqueId,
                        normFile,
                        normPath,
                        normVersion,
                        pathId,
                        byteStart,
                        byteSize,
                        type,
                        utf8Name,
                        utf8Container,
                        sourceFile,
                        realObject: null,
                        tag: null);
                }

                string effectiveHash = string.IsNullOrEmpty(sourceHash)
                    ? AssetHandle.BuildSourceHash(normFile, normPath)
                    : sourceHash;
                string uniqueIdFileName = string.IsNullOrWhiteSpace(normFile) ? "unknown" : normFile;

                SourceOriginRecord origin = GetOrAddOriginUnlocked(
                    normFile,
                    normPath,
                    effectiveHash,
                    normVersion,
                    uniqueIdFileName,
                    uniqueIdPrefix: null);

                int nameId = utf8Name.IsEmpty ? 0 : _stringPool.GetOrAddUtf8(utf8Name);
                SplitAndInternContainerUtf8Unlocked(utf8Container, out int dirId, out int leafId);
                var key = new AssetHandleKey(origin.KeyOriginId, pathId);
                return UpsertRecordPreInternedUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    nameId,
                    dirId,
                    leafId,
                    sourceFile,
                    realObject: null,
                    tag: null,
                    customUniqueId: null);
            }
        }

        public bool TryGetIndex(AssetHandleKey key, out int index)
        {
            lock (_syncRoot)
            {
                return _indexByKey.TryGetValue(key, out index);
            }
        }

        public bool TryGetIndexByUniqueId(string? uniqueId, out int index)
        {
            if (string.IsNullOrEmpty(uniqueId))
            {
                index = -1;
                return false;
            }

            return TryGetIndexByUniqueId(uniqueId.AsSpan(), out index);
        }

        public bool TryGetIndexByUniqueId(ReadOnlySpan<char> uniqueId, out int index)
        {
            if (uniqueId.IsEmpty)
            {
                index = -1;
                return false;
            }

            lock (_syncRoot)
            {
                if (AssetHandleKey.TryParseUniqueIdWithPrefix(
                    uniqueId,
                    out ReadOnlySpan<char> originPrefix,
                    out _,
                    out _,
                    out long parsedPathId,
                    out bool isCanonicalPathId) && isCanonicalPathId)
                {
                    var prefixLookup = _keyOriginIdByPrefix.GetAlternateLookup<ReadOnlySpan<char>>();
                    if (prefixLookup.TryGetValue(originPrefix, out int keyOriginId))
                    {
                        var key = new AssetHandleKey(keyOriginId, parsedPathId);
                        if (_indexByKey.TryGetValue(key, out index))
                        {
                            return true;
                        }
                    }
                }

                if (_indexByCustomUniqueId != null && _indexByCustomUniqueId.Count > 0)
                {
                    var customLookup = _indexByCustomUniqueId.GetAlternateLookup<ReadOnlySpan<char>>();
                    if (customLookup.TryGetValue(uniqueId, out index))
                    {
                        return true;
                    }
                }

                index = -1;
                return false;
            }
        }

        public AssetHandleKey GetKey(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                SourceOriginRecord origin = _origins[_originIds[index]];
                if (_customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out string? customUid))
                {
                    if (AssetHandleKey.TryParseUniqueIdWithPrefix(
                        customUid.AsSpan(),
                        out _,
                        out _,
                        out _,
                        out long parsedPathId,
                        out bool isCanonicalPathId) && isCanonicalPathId)
                    {
                        return new AssetHandleKey(origin.KeyOriginId, parsedPathId);
                    }

                    return new AssetHandleKey(GetOrAddKeyOriginIdUnlocked(customUid), _pathIds[index]);
                }

                return new AssetHandleKey(origin.KeyOriginId, _pathIds[index]);
            }
        }

        public ClassIDType GetType(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                return (ClassIDType)Volatile.Read(ref snap.ClassIds[index]);
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return (ClassIDType)_classIds[index];
            }
        }

        public long GetPathId(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                return Volatile.Read(ref snap.PathIds[index]);
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _pathIds[index];
            }
        }

        public long GetByteStart(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                return Volatile.Read(ref snap.ByteStarts[index]);
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _byteStarts[index];
            }
        }

        public long GetByteSize(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                return Volatile.Read(ref snap.ByteSizes[index]);
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _byteSizes[index];
            }
        }

        public string GetName(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                int nameId = Volatile.Read(ref snap.NameIds[index]);
                if ((uint)nameId < (uint)snap.StringPool.Count)
                {
                    return snap.StringPool.GetString(nameId);
                }
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _stringPool.GetString(_nameIds[index]);
            }
        }

        public string GetContainer(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                long s1 = Volatile.Read(ref _seqlockSequence);
                if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence)
                {
                    Thread.MemoryBarrier();
                    int dirId = Volatile.Read(ref snap.ContainerDirIds[index]);
                    int leafId = Volatile.Read(ref snap.ContainerLeafIds[index]);
                    Thread.MemoryBarrier();
                    if ((uint)dirId < (uint)snap.ContainerPaths.NodeCount
                        && (uint)leafId < (uint)snap.StringPool.Count
                        && Volatile.Read(ref _seqlockSequence) == s1)
                    {
                        return snap.ContainerPaths.GetConcatenatedString(
                            dirId,
                            snap.StringPool.GetValidUtf8Span(leafId));
                    }
                }
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _containerPathTable.GetConcatenatedString(
                    _containerDirIds[index],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[index]));
            }
        }

        public string GetSerializedFileName(int index) => GetOrigin(index).SerializedFileName;

        public string GetOriginalPath(int index) => GetOrigin(index).OriginalPath;

        public string GetSourceHash(int index) => GetOrigin(index).SourceHash;

        public string GetUnityVersion(int index) => GetOrigin(index).UnityVersion;

        public SourceOriginRecord GetOrigin(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                int originId = Volatile.Read(ref snap.OriginIds[index]);
                if ((uint)originId < (uint)snap.Origins.Length)
                {
                    return snap.Origins[originId];
                }
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _origins[_originIds[index]];
            }
        }

        public SerializedFile? GetSourceFile(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                if (_sourceFilesByIndex != null && _sourceFilesByIndex.TryGetValue(index, out SerializedFile? file))
                {
                    return file;
                }
                if (_sourceFileByOriginId != null && _sourceFileByOriginId.TryGetValue(_originIds[index], out SerializedFile? originFile))
                {
                    return originFile;
                }
                return null;
            }
        }

        public Object? GetRealObject(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                if (_realObjectsByIndex != null && _realObjectsByIndex.TryGetValue(index, out Object? obj))
                {
                    return obj;
                }
                return null;
            }
        }

        public object? GetTag(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                if (_tagsByIndex != null && _tagsByIndex.TryGetValue(index, out object? tag))
                {
                    return tag;
                }
                return null;
            }
        }

        public string GetUniqueId(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                long s1 = Volatile.Read(ref _seqlockSequence);
                if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence && Volatile.Read(ref _customUniqueIdsByIndex) == null)
                {
                    Thread.MemoryBarrier();
                    int originId = Volatile.Read(ref snap.OriginIds[index]);
                    long pathId = Volatile.Read(ref snap.PathIds[index]);
                    bool hasNoCustom = Volatile.Read(ref _customUniqueIdsByIndex) == null;
                    Thread.MemoryBarrier();
                    if ((uint)originId < (uint)snap.Origins.Length
                        && hasNoCustom
                        && Volatile.Read(ref _seqlockSequence) == s1)
                    {
                        SourceOriginRecord origin = snap.Origins[originId];
                        return string.Concat(origin.UniqueIdPrefix, "#", pathId.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                if (_customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out string? customUid))
                {
                    return customUid;
                }

                SourceOriginRecord origin = _origins[_originIds[index]];
                return string.Concat(origin.UniqueIdPrefix, "#", _pathIds[index].ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// Lock-amortized read-only snapshot view over <see cref="AssetIndexArena"/> columns.
        /// Valid only for the duration of the <see cref="ExecuteReadLocked{TState}"/> callback;
        /// callbacks must not call back into the owning arena or escape the view.
        /// </summary>
        public readonly struct ArenaReadView
        {
            private readonly AssetIndexArena _arena;
            private readonly int[] _originIds;
            private readonly long[] _pathIds;
            private readonly long[] _byteStarts;
            private readonly long[] _byteSizes;
            private readonly int[] _classIds;
            private readonly int[] _nameIds;
            private readonly int[] _containerDirIds;
            private readonly int[] _containerLeafIds;
            private readonly Dictionary<int, SerializedFile>? _sourceFileByOriginId;
            private readonly Dictionary<int, SerializedFile?>? _sourceFilesByIndex;
            private readonly List<SourceOriginRecord> _origins;
            private readonly Dictionary<int, string>? _customUniqueIdsByIndex;
            private readonly Utf8StringPool _stringPool;
            private readonly CompactPathSegmentTable _containerPathTable;
            private readonly int _count;
            private readonly long _mutationVersion;

            internal ArenaReadView(AssetIndexArena arena)
            {
                _arena = arena;
                _originIds = arena._originIds;
                _pathIds = arena._pathIds;
                _byteStarts = arena._byteStarts;
                _byteSizes = arena._byteSizes;
                _classIds = arena._classIds;
                _nameIds = arena._nameIds;
                _containerDirIds = arena._containerDirIds;
                _containerLeafIds = arena._containerLeafIds;
                _sourceFileByOriginId = arena._sourceFileByOriginId;
                _sourceFilesByIndex = arena._sourceFilesByIndex;
                _origins = arena._origins;
                _customUniqueIdsByIndex = arena._customUniqueIdsByIndex;
                _stringPool = arena._stringPool;
                _containerPathTable = arena._containerPathTable;
                _count = arena._count;
                _mutationVersion = arena._mutationVersion;
            }

            public int Count => _count;
            public int OriginCount => _origins.Count - 1;
            public long MutationVersion => _mutationVersion;
            public bool HasPerIndexSourceFileOverrides => _sourceFilesByIndex != null && _sourceFilesByIndex.Count > 0;

            public int[] GetNameLexRanksSnapshot() => _stringPool.GetLexRanksSnapshot();

            public (int[] DirRanks, int[] PrefixRangeEnds, int[] LeafRanks) GetContainerLexRanksSnapshot()
            {
                var (dirRanks, prefixRangeEnds) = _containerPathTable.GetLexRankIndexSnapshot();
                int[] leafRanks = _stringPool.GetLeafLexRanksSnapshot();
                return (dirRanks, prefixRangeEnds, leafRanks);
            }

            public int[] GetIndicesForClass(ClassIDType type) => _arena.GetIndicesForClassUnlocked(type);

            public int[] GetIndicesForClasses(IReadOnlyCollection<ClassIDType> types) => _arena.GetIndicesForClassesUnlocked(types);

            public bool TryGetPerIndexSourceFileOverride(int index, out SerializedFile? file)
            {
                ValidateIndex(index);
                if (_sourceFilesByIndex != null && _sourceFilesByIndex.TryGetValue(index, out file))
                {
                    return true;
                }

                file = null;
                return false;
            }

            public string[] GetOriginSourceFileUnityVersionsSnapshot()
            {
                int originTotal = _origins.Count;
                string[] versions = new string[originTotal];
                Array.Fill(versions, string.Empty);
                if (_sourceFileByOriginId != null && _sourceFileByOriginId.Count > 0)
                {
                    foreach (var kvp in _sourceFileByOriginId)
                    {
                        if ((uint)kvp.Key < (uint)originTotal)
                        {
                            versions[kvp.Key] = kvp.Value?.unityVersion ?? string.Empty;
                        }
                    }
                }

                return versions;
            }

            public SourceOriginRecord GetOriginById(int originId)
            {
                if ((uint)originId >= (uint)_origins.Count)
                {
                    throw new ArgumentOutOfRangeException(nameof(originId), originId, $"OriginId must be in [0, {_origins.Count}).");
                }

                return _origins[originId];
            }

            public CompactArenaRecord GetCompactRecord(int index)
            {
                ValidateIndex(index);
                return new CompactArenaRecord(
                    index,
                    _originIds[index],
                    _pathIds[index],
                    _byteStarts[index],
                    _byteSizes[index],
                    (ClassIDType)_classIds[index],
                    _nameIds[index],
                    _containerDirIds[index],
                    _containerLeafIds[index]);
            }

            public SourceOriginRecord GetOrigin(int index)
            {
                ValidateIndex(index);
                return _origins[_originIds[index]];
            }

            public ReadOnlySpan<byte> GetNameUtf8(int index)
            {
                ValidateIndex(index);
                return _stringPool.GetValidUtf8Span(_nameIds[index]);
            }

            [Obsolete("Allocates a new byte[] on every call because directory paths are reconstructed from a segment DAG. Use GetContainerDirUtf8Length + CopyContainerDirUtf8 for zero-allocation access, or ToContainerDirUtf8Array if a heap array is needed.")]
            public ReadOnlySpan<byte> GetContainerDirUtf8(int index) =>
                ToContainerDirUtf8Array(index);

            public byte[] ToContainerDirUtf8Array(int index)
            {
                ValidateIndex(index);
                return _containerPathTable.ToUtf8Array(_containerDirIds[index]);
            }

            public int GetContainerDirUtf8Length(int containerDirId) =>
                _containerPathTable.GetUtf8Length(containerDirId);

            public int CopyContainerDirUtf8(int containerDirId, Span<byte> destination) =>
                _containerPathTable.WritePathUtf8(containerDirId, destination);

            public ReadOnlySpan<byte> GetContainerLeafUtf8(int index)
            {
                ValidateIndex(index);
                return _stringPool.GetValidUtf8Span(_containerLeafIds[index]);
            }

            public ReadOnlySpan<byte> GetUtf8ById(int stringId) => _stringPool.GetValidUtf8Span(stringId);

            public bool HasCustomUniqueId(int index)
            {
                ValidateIndex(index);
                return _customUniqueIdsByIndex != null && _customUniqueIdsByIndex.ContainsKey(index);
            }

            public bool TryGetCustomUniqueId(int index, out string? customUniqueId)
            {
                ValidateIndex(index);
                if (_customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out customUniqueId))
                {
                    return true;
                }

                customUniqueId = null;
                return false;
            }

            public string GetUniqueId(int index)
            {
                ValidateIndex(index);
                if (_customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out string? customUid))
                {
                    return customUid;
                }

                SourceOriginRecord origin = _origins[_originIds[index]];
                return string.Concat(origin.UniqueIdPrefix, "#", _pathIds[index].ToString(CultureInfo.InvariantCulture));
            }

            public bool TryFormatUniqueIdUtf8(int index, Span<byte> destination, out int written)
            {
                ValidateIndex(index);
                if (_customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out string? customUid))
                {
                    return Encoding.UTF8.TryGetBytes(customUid.AsSpan(), destination, out written);
                }

                byte[] prefixUtf8 = _origins[_originIds[index]].UniqueIdPrefixUtf8;
                if (destination.Length < prefixUtf8.Length + 2)
                {
                    written = 0;
                    return false;
                }

                prefixUtf8.CopyTo(destination);
                destination[prefixUtf8.Length] = (byte)'#';
                int numberOffset = prefixUtf8.Length + 1;
                if (!_pathIds[index].TryFormat(destination.Slice(numberOffset), out int numWritten, default, CultureInfo.InvariantCulture))
                {
                    written = 0;
                    return false;
                }

                written = numberOffset + numWritten;
                return true;
            }

            public bool UniqueIdContainsOrdinalIgnoreCase(int index, ReadOnlySpan<byte> needleUtf8)
            {
                ValidateIndex(index);
                if (needleUtf8.IsEmpty)
                {
                    return false;
                }

                int maxLen;
                if (_customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out string? customUid))
                {
                    maxLen = Encoding.UTF8.GetMaxByteCount(customUid.Length);
                }
                else
                {
                    maxLen = _origins[_originIds[index]].UniqueIdPrefixUtf8.Length + 1 + 21;
                }

                byte[]? rented = null;
                Span<byte> buf = maxLen <= 256
                    ? stackalloc byte[256]
                    : (rented = ArrayPool<byte>.Shared.Rent(maxLen));
                try
                {
                    if (!TryFormatUniqueIdUtf8(index, buf, out int written))
                    {
                        return false;
                    }

                    ReadOnlySpan<byte> uidUtf8 = buf.Slice(0, written);
                    if (Utf8StringPool.IsAscii(needleUtf8) && Utf8StringPool.IsAscii(uidUtf8))
                    {
                        return uidUtf8.Length >= needleUtf8.Length
                            && Utf8StringPool.ContainsAsciiIgnoreCaseMixedNeedle(uidUtf8, needleUtf8);
                    }

                    return Utf8StringPool.ContainsUtf8Fallback(uidUtf8, needleUtf8);
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }

            public ClassIDType GetType(int index)
            {
                ValidateIndex(index);
                return (ClassIDType)_classIds[index];
            }

            public long GetPathId(int index)
            {
                ValidateIndex(index);
                return _pathIds[index];
            }

            public long GetByteStart(int index)
            {
                ValidateIndex(index);
                return _byteStarts[index];
            }

            public long GetByteSize(int index)
            {
                ValidateIndex(index);
                return _byteSizes[index];
            }

            public int GetOriginId(int index)
            {
                ValidateIndex(index);
                return _originIds[index];
            }

            public int GetNameId(int index)
            {
                ValidateIndex(index);
                return _nameIds[index];
            }

            public int GetContainerDirId(int index)
            {
                ValidateIndex(index);
                return _containerDirIds[index];
            }

            public int GetContainerLeafId(int index)
            {
                ValidateIndex(index);
                return _containerLeafIds[index];
            }

            public SerializedFile? GetSourceFile(int index)
            {
                ValidateIndex(index);
                if (_sourceFilesByIndex != null && _sourceFilesByIndex.TryGetValue(index, out SerializedFile? file))
                {
                    return file;
                }

                if (_sourceFileByOriginId != null && _sourceFileByOriginId.TryGetValue(_originIds[index], out SerializedFile? originFile))
                {
                    return originFile;
                }

                return null;
            }

            public string GetName(int index)
            {
                ValidateIndex(index);
                return _stringPool.GetString(_nameIds[index]);
            }

            public string GetContainer(int index)
            {
                ValidateIndex(index);
                return _containerPathTable.GetConcatenatedString(
                    _containerDirIds[index],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[index]));
            }

            public bool NameContainsOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle)
            {
                ValidateIndex(index);
                return _stringPool.ContainsOrdinalIgnoreCase(
                    _nameIds[index],
                    upperAsciiNeedle,
                    charNeedle,
                    isAsciiNeedle,
                    canMatchPureAscii: isAsciiNeedle || CanNeedleMatchPureAscii(charNeedle));
            }

            public bool NameContainsOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii)
            {
                ValidateIndex(index);
                return _stringPool.ContainsOrdinalIgnoreCase(
                    _nameIds[index],
                    upperAsciiNeedle,
                    charNeedle,
                    isAsciiNeedle,
                    canMatchPureAscii);
            }

            public bool ContainerContainsOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle)
            {
                ValidateIndex(index);
                return _containerPathTable.ContainsTwoPartOrdinalIgnoreCase(
                    _containerDirIds[index],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[index]),
                    upperAsciiNeedle,
                    charNeedle,
                    isAsciiNeedle,
                    leafGuaranteedNoSeparators: true,
                    canMatchPureAscii: isAsciiNeedle || CanNeedleMatchPureAscii(charNeedle));
            }

            public bool ContainerContainsOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii)
            {
                ValidateIndex(index);
                return _containerPathTable.ContainsTwoPartOrdinalIgnoreCase(
                    _containerDirIds[index],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[index]),
                    upperAsciiNeedle,
                    charNeedle,
                    isAsciiNeedle,
                    leafGuaranteedNoSeparators: true,
                    canMatchPureAscii);
            }

            public bool ContainerContainsOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<bool> dirMatchMask,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii)
            {
                bool needleHasNoSeparator = isAsciiNeedle
                    ? upperAsciiNeedle.IndexOfAny((byte)'/', (byte)'\\') < 0
                    : charNeedle.IndexOfAny('/', '\\') < 0;
                return ContainerContainsOrdinalIgnoreCase(
                    index,
                    dirMatchMask,
                    upperAsciiNeedle,
                    charNeedle,
                    isAsciiNeedle,
                    canMatchPureAscii,
                    needleHasNoSeparator);
            }

            public bool ContainerContainsOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<bool> dirMatchMask,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii,
                bool needleHasNoSeparator)
            {
                ValidateIndex(index);
                int dirId = _containerDirIds[index];
                bool dirInMask = (uint)dirId < (uint)dirMatchMask.Length;
                if (dirInMask && dirMatchMask[dirId])
                {
                    return true;
                }

                int leafId = _containerLeafIds[index];
                if (leafId <= 0 && dirInMask)
                {
                    return false;
                }

                if (dirId <= 0 || (dirInMask && _containerPathTable.HasTrailingSeparator(dirId) && needleHasNoSeparator))
                {
                    return _stringPool.ContainsOrdinalIgnoreCase(leafId, upperAsciiNeedle, charNeedle, isAsciiNeedle, canMatchPureAscii);
                }

                return _containerPathTable.ContainsTwoPartOrdinalIgnoreCase(
                    dirId,
                    _stringPool.GetValidUtf8Span(leafId),
                    upperAsciiNeedle,
                    charNeedle,
                    isAsciiNeedle,
                    leafGuaranteedNoSeparators: true,
                    canMatchPureAscii);
            }

            public bool[] BuildContainerDirMatchMask(ReadOnlySpan<char> needle) =>
                _containerPathTable.BuildDirMatchMask(needle);

            public bool[] BuildContainerDirMatchMask(ReadOnlySpan<char> needle, out int dirCount) =>
                _containerPathTable.BuildDirMatchMask(needle, out dirCount);

            public bool[] BuildContainerDirMatchMask(
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii,
                out int dirCount) =>
                _containerPathTable.BuildDirMatchMask(upperAsciiNeedle, charNeedle, isAsciiNeedle, canMatchPureAscii, out dirCount);

            public bool ContainerContainsPathNormalizedOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<byte> upperAsciiNormalizedNeedle,
                ReadOnlySpan<char> normalizedCharNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii)
            {
                ValidateIndex(index);
                return _containerPathTable.ContainsTwoPartPathNormalizedOrdinalIgnoreCase(
                    _containerDirIds[index],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[index]),
                    upperAsciiNormalizedNeedle,
                    normalizedCharNeedle,
                    isAsciiNeedle,
                    leafGuaranteedNoSeparators: true,
                    canMatchPureAscii);
            }

            public bool ContainerContainsPathNormalizedOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<bool> dirMatchMask,
                ReadOnlySpan<byte> upperAsciiNormalizedNeedle,
                ReadOnlySpan<char> normalizedCharNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii)
            {
                bool needleHasNoSeparator = isAsciiNeedle
                    ? upperAsciiNormalizedNeedle.IndexOfAny((byte)'/', (byte)'\\') < 0
                    : normalizedCharNeedle.IndexOfAny('/', '\\') < 0;
                return ContainerContainsPathNormalizedOrdinalIgnoreCase(
                    index,
                    dirMatchMask,
                    upperAsciiNormalizedNeedle,
                    normalizedCharNeedle,
                    isAsciiNeedle,
                    canMatchPureAscii,
                    needleHasNoSeparator);
            }

            public bool ContainerContainsPathNormalizedOrdinalIgnoreCase(
                int index,
                ReadOnlySpan<bool> dirMatchMask,
                ReadOnlySpan<byte> upperAsciiNormalizedNeedle,
                ReadOnlySpan<char> normalizedCharNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii,
                bool needleHasNoSeparator)
            {
                ValidateIndex(index);
                int dirId = _containerDirIds[index];
                bool dirInMask = (uint)dirId < (uint)dirMatchMask.Length;
                if (dirInMask && dirMatchMask[dirId])
                {
                    return true;
                }

                int leafId = _containerLeafIds[index];
                if (leafId <= 0 && dirInMask)
                {
                    return false;
                }

                if (dirId <= 0 || (dirInMask && _containerPathTable.HasTrailingSeparator(dirId) && needleHasNoSeparator))
                {
                    return _stringPool.ContainsOrdinalIgnoreCase(leafId, upperAsciiNormalizedNeedle, normalizedCharNeedle, isAsciiNeedle, canMatchPureAscii);
                }

                return _containerPathTable.ContainsTwoPartPathNormalizedOrdinalIgnoreCase(
                    dirId,
                    _stringPool.GetValidUtf8Span(leafId),
                    upperAsciiNormalizedNeedle,
                    normalizedCharNeedle,
                    isAsciiNeedle,
                    leafGuaranteedNoSeparators: true,
                    canMatchPureAscii);
            }

            public bool[] BuildContainerDirMatchMaskNormalized(ReadOnlySpan<char> needle) =>
                _containerPathTable.BuildDirMatchMaskNormalized(needle);

            public bool[] BuildContainerDirMatchMaskNormalized(ReadOnlySpan<char> needle, out int dirCount) =>
                _containerPathTable.BuildDirMatchMaskNormalized(needle, out dirCount);

            public bool[] BuildContainerDirMatchMaskNormalized(
                ReadOnlySpan<byte> upperAsciiNormalizedNeedle,
                ReadOnlySpan<char> normalizedCharNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii,
                out int dirCount) =>
                _containerPathTable.BuildDirMatchMaskNormalized(upperAsciiNormalizedNeedle, normalizedCharNeedle, isAsciiNeedle, canMatchPureAscii, out dirCount);

            public bool ContainerContainsFbxSegment(int index)
            {
                ValidateIndex(index);
                if (_containerPathTable.HasFbxSegment(_containerDirIds[index]))
                {
                    return true;
                }

                return _stringPool.ContainerContainsFbxSegment(0, _containerLeafIds[index]);
            }

            public int CompareNameOrdinalIgnoreCase(int leftIndex, int rightIndex)
            {
                ValidateIndex(leftIndex);
                ValidateIndex(rightIndex);
                return _stringPool.CompareOrdinalIgnoreCase(_nameIds[leftIndex], _nameIds[rightIndex]);
            }

            public int CompareContainerOrdinalIgnoreCase(int leftIndex, int rightIndex)
            {
                ValidateIndex(leftIndex);
                ValidateIndex(rightIndex);
                return _containerPathTable.CompareTwoPartOrdinalIgnoreCase(
                    _containerDirIds[leftIndex],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[leftIndex]),
                    _containerDirIds[rightIndex],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[rightIndex]));
            }

            public int CompareNameIdsOrdinalIgnoreCase(int leftNameId, int rightNameId) =>
                _stringPool.CompareOrdinalIgnoreCase(leftNameId, rightNameId);

            public int CompareContainerIdsOrdinalIgnoreCase(int leftDirId, int leftLeafId, int rightDirId, int rightLeafId) =>
                _containerPathTable.CompareTwoPartOrdinalIgnoreCase(
                    leftDirId,
                    _stringPool.GetValidUtf8Span(leftLeafId),
                    rightDirId,
                    _stringPool.GetValidUtf8Span(rightLeafId));

            private void ValidateIndex(int index)
            {
                if ((uint)index >= (uint)_count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index), index, $"Index must be in [0, {_count}).");
                }
            }
        }

        public readonly struct ArenaWriteView
        {
            private readonly AssetIndexArena _arena;

            internal ArenaWriteView(AssetIndexArena arena)
            {
                _arena = arena;
            }

            public void ReserveCapacity(int requiredTotalRows)
            {
                _arena.ReserveSourceRowsUnlocked(requiredTotalRows);
            }

            public SourceOriginRecord GetOrAddOrigin(
                string? serializedFileName,
                string? originalPath,
                string? sourceHash,
                string? unityVersion,
                string? uniqueIdFileName = null,
                string? uniqueIdPrefix = null)
            {
                string normFile = serializedFileName ?? string.Empty;
                string normPath = originalPath ?? string.Empty;
                string effectiveHash = string.IsNullOrEmpty(sourceHash)
                    ? AssetHandle.BuildSourceHash(normFile, normPath)
                    : sourceHash;
                string uidFile = string.IsNullOrWhiteSpace(uniqueIdFileName)
                    ? (string.IsNullOrWhiteSpace(normFile) ? "unknown" : normFile)
                    : uniqueIdFileName;
                return _arena.GetOrAddOriginUnlocked(normFile, normPath, effectiveHash, unityVersion ?? string.Empty, uidFile, uniqueIdPrefix);
            }

            public SourceOriginRecord GetOrAddOrigin(AssetHandleOrigin handleOrigin)
            {
                return _arena.GetOrAddOriginUnlocked(
                    handleOrigin.SerializedFileName,
                    handleOrigin.OriginalPath,
                    handleOrigin.SourceHash,
                    handleOrigin.UnityVersion,
                    handleOrigin.UniqueIdFileName,
                    handleOrigin.UniqueIdPrefix);
            }

            public int InternUtf8(ReadOnlySpan<byte> utf8Bytes)
            {
                return utf8Bytes.IsEmpty ? 0 : _arena._stringPool.GetOrAddUtf8(utf8Bytes);
            }

            public void SplitAndInternContainerUtf8(ReadOnlySpan<byte> utf8Container, out int dirId, out int leafId)
            {
                _arena.SplitAndInternContainerUtf8Unlocked(utf8Container, out dirId, out leafId);
            }

            public int AddCanonicalRecordUtf8(
                SourceOriginRecord origin,
                long pathId,
                ClassIDType type,
                long byteStart,
                long byteSize,
                ReadOnlySpan<byte> utf8Name,
                ReadOnlySpan<byte> utf8Container = default,
                SerializedFile? sourceFile = null,
                string? customUniqueId = null,
                bool preserveIndexedRow = false)
            {
                if (!string.IsNullOrEmpty(customUniqueId))
                {
                    return _arena.UpsertCustomOrParsedUniqueIdUtf8Unlocked(
                        customUniqueId,
                        origin.SerializedFileName,
                        origin.OriginalPath,
                        origin.UnityVersion,
                        pathId,
                        byteStart,
                        byteSize,
                        type,
                        utf8Name,
                        utf8Container,
                        sourceFile,
                        realObject: null,
                        tag: null);
                }

                int nameId = utf8Name.IsEmpty ? 0 : _arena._stringPool.GetOrAddUtf8(utf8Name);
                _arena.SplitAndInternContainerUtf8Unlocked(utf8Container, out int dirId, out int leafId);
                var key = new AssetHandleKey(origin.KeyOriginId, pathId);
                return _arena.UpsertRecordPreInternedUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    nameId,
                    dirId,
                    leafId,
                    sourceFile,
                    realObject: null,
                    tag: null,
                    customUniqueId: null,
                    preserveIndexedRow);
            }

            public int AddCanonicalRecordPreInterned(
                SourceOriginRecord origin,
                long pathId,
                ClassIDType type,
                long byteStart,
                long byteSize,
                int nameId,
                int containerDirId,
                int containerLeafId,
                SerializedFile? sourceFile = null,
                string? customUniqueId = null,
                bool preserveIndexedRow = false)
            {
                if (!string.IsNullOrEmpty(customUniqueId))
                {
                    return _arena.UpsertCustomOrParsedUniqueIdPreInternedUnlocked(
                        customUniqueId,
                        origin.SerializedFileName,
                        origin.OriginalPath,
                        origin.UnityVersion,
                        pathId,
                        byteStart,
                        byteSize,
                        type,
                        nameId,
                        containerDirId,
                        containerLeafId,
                        sourceFile,
                        realObject: null,
                        tag: null);
                }

                var key = new AssetHandleKey(origin.KeyOriginId, pathId);
                return _arena.UpsertRecordPreInternedUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    nameId,
                    containerDirId,
                    containerLeafId,
                    sourceFile,
                    realObject: null,
                    tag: null,
                    customUniqueId: null,
                    preserveIndexedRow);
            }
            public bool ApplyContainer(AssetHandleKey key, AssetContainerPath container)
            {
                return _arena.ApplyContainerUnlocked(key, container);
            }
        }

        public void ExecuteWriteLocked<TState>(TState state, Action<ArenaWriteView, TState> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_syncRoot)
            {
                _writeBatchDepth++;
                BeginMutationUnlocked(bumpLogicalVersion: false);
                try
                {
                    action(new ArenaWriteView(this), state);
                }
                finally
                {
                    _writeBatchDepth--;
                    bool shouldPublish = _writeBatchDepth > 0 || _snapshotDirtyInBatch || _seqlockLogicalMutationPending;
                    if (_writeBatchDepth == 0)
                    {
                        _snapshotDirtyInBatch = false;
                    }

                    EndMutationUnlocked(shouldPublish);
                }
            }
        }

        /// <summary>
        /// Finalizes indexing by trimming excess backing capacity and releasing container priority storage.
        /// </summary>
        public void CompleteIndexing()
        {
            lock (_syncRoot)
            {
                TrimExcessUnlocked(releaseContainerPriorities: true);
            }
        }

        /// <summary>
        /// Trims excess backing capacity while preserving container priority storage for subsequent updates.
        /// </summary>
        public void TrimExcess()
        {
            lock (_syncRoot)
            {
                TrimExcessUnlocked(releaseContainerPriorities: false);
            }
        }

        private void TrimExcessUnlocked(bool releaseContainerPriorities)
        {
            BeginMutationUnlocked(bumpLogicalVersion: false);
            try
            {
                if (releaseContainerPriorities)
                {
                    _containerPriorities = null;
                }

                int targetCap = _count == 0 ? DefaultInitialCapacity : _count;
                if (_originIds.Length > targetCap)
                {
                    Array.Resize(ref _originIds, targetCap);
                    Array.Resize(ref _pathIds, targetCap);
                    Array.Resize(ref _byteStarts, targetCap);
                    Array.Resize(ref _byteSizes, targetCap);
                    Array.Resize(ref _classIds, targetCap);
                    Array.Resize(ref _nameIds, targetCap);
                    Array.Resize(ref _containerDirIds, targetCap);
                    Array.Resize(ref _containerLeafIds, targetCap);
                    if (_containerPriorities != null)
                    {
                        Array.Resize(ref _containerPriorities, targetCap);
                    }
                }

                _origins.TrimExcess();
                _indexByKey.TrimExcess();
                _indicesByOriginId.TrimExcess();
                for (int i = 0; i < _indicesByOriginId.Count; i++)
                {
                    List<int> list = _indicesByOriginId[i];
                    if (list.Capacity > list.Count && list.Capacity > 4)
                    {
                        list.TrimExcess();
                    }
                }

                foreach (var list in _originIdsByFileName.Values)
                {
                    if (list.Capacity > list.Count && list.Capacity > 2)
                    {
                        list.TrimExcess();
                    }
                }

                if (_pendingCount == 0 && _pendingQueue.Length > DefaultInitialCapacity)
                {
                    _pendingQueue = new int[DefaultInitialCapacity];
                    _pendingHead = 0;
                    _pendingTail = 0;
                }

                _stringPool.TrimExcess();
                _containerPathTable.TrimExcess();
            }
            finally
            {
                EndMutationUnlocked();
            }
        }

        /// <summary>
        /// Acquires the arena read lock once and executes <paramref name="action"/> against a zero-allocation
        /// <see cref="ArenaReadView"/>. Callbacks must not invoke methods on this arena instance.
        /// </summary>
        public void ExecuteReadLocked<TState>(TState state, Action<ArenaReadView, TState> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            lock (_syncRoot)
            {
                action(new ArenaReadView(this), state);
            }
        }

        /// <summary>
        /// Acquires the arena read lock once and executes <paramref name="func"/> against a zero-allocation
        /// <see cref="ArenaReadView"/>. Callbacks must not invoke methods on this arena instance.
        /// </summary>
        public TResult ExecuteReadLocked<TState, TResult>(TState state, Func<ArenaReadView, TState, TResult> func)
        {
            ArgumentNullException.ThrowIfNull(func);
            lock (_syncRoot)
            {
                return func(new ArenaReadView(this), state);
            }
        }

        public AssetHandle MaterializeHandle(int index)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index < (uint)snap.Count)
            {
                return new AssetHandle(this, index, snap.Generation);
            }

            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return new AssetHandle(this, index, _generation);
            }
        }

        internal bool TryGetTypeAndOrigin(int index, int generation, out ClassIDType type, out SourceOriginRecord origin)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if (generation != snap.Generation || (uint)index >= (uint)snap.Count)
            {
                type = default;
                origin = SourceOriginRecord.Empty;
                return false;
            }

            long s1 = Volatile.Read(ref _seqlockSequence);
            if ((s1 & 1) == 0 && s1 == snap.SeqlockSequence)
            {
                Thread.MemoryBarrier();
                int originId = Volatile.Read(ref snap.OriginIds[index]);
                int classId = Volatile.Read(ref snap.ClassIds[index]);
                Thread.MemoryBarrier();
                if ((uint)originId < (uint)snap.Origins.Length && Volatile.Read(ref _seqlockSequence) == s1)
                {
                    type = (ClassIDType)classId;
                    origin = snap.Origins[originId];
                    return true;
                }
            }

            lock (_syncRoot)
            {
                if (generation != _generation || (uint)index >= (uint)_count)
                {
                    type = default;
                    origin = SourceOriginRecord.Empty;
                    return false;
                }

                type = (ClassIDType)_classIds[index];
                origin = _origins[_originIds[index]];
                return true;
            }
        }

        internal bool TryMaterializeHandle(int index, out AssetHandle? handle)
        {
            ArenaReadSnapshot snap = Volatile.Read(ref _publishedSnapshot);
            if ((uint)index >= (uint)snap.Count)
            {
                handle = null;
                return false;
            }

            handle = new AssetHandle(this, index, snap.Generation);
            return true;
        }

        public int[] GetIndicesForFile(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return Array.Empty<int>();
            }

            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(fileName, out List<int>? originIds) || originIds == null || originIds.Count == 0)
                {
                    return Array.Empty<int>();
                }

                if (originIds.Count == 1)
                {
                    List<int> list = _indicesByOriginId[originIds[0]];
                    return list.Count == 0 ? Array.Empty<int>() : list.ToArray();
                }

                int total = 0;
                for (int i = 0; i < originIds.Count; i++)
                {
                    total += _indicesByOriginId[originIds[i]].Count;
                }

                if (total == 0)
                {
                    return Array.Empty<int>();
                }

                int[] result = new int[total];
                int offset = 0;
                for (int i = 0; i < originIds.Count; i++)
                {
                    List<int> list = _indicesByOriginId[originIds[i]];
                    list.CopyTo(result, offset);
                    offset += list.Count;
                }

                return result;
            }
        }

        public int CountIndicesForFile(string? fileName, IReadOnlySet<ClassIDType>? typeFilter = null)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return 0;
            }

            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(fileName, out List<int>? originIds) || originIds == null || originIds.Count == 0)
                {
                    return 0;
                }

                int total = 0;
                for (int o = 0; o < originIds.Count; o++)
                {
                    List<int> list = _indicesByOriginId[originIds[o]];
                    if (typeFilter == null)
                    {
                        total += list.Count;
                    }
                    else
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (typeFilter.Contains((ClassIDType)_classIds[list[i]]))
                            {
                                total++;
                            }
                        }
                    }
                }

                return total;
            }
        }

        public int[] GetIndicesForFile(string? fileName, IReadOnlySet<ClassIDType>? typeFilter, int maxCount = int.MaxValue)
        {
            if (typeFilter == null && maxCount == int.MaxValue)
            {
                return GetIndicesForFile(fileName);
            }

            if (string.IsNullOrWhiteSpace(fileName) || maxCount <= 0)
            {
                return Array.Empty<int>();
            }

            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(fileName, out List<int>? originIds) || originIds == null || originIds.Count == 0)
                {
                    return Array.Empty<int>();
                }

                var matched = new List<int>();
                for (int o = 0; o < originIds.Count && matched.Count < maxCount; o++)
                {
                    List<int> list = _indicesByOriginId[originIds[o]];
                    for (int i = 0; i < list.Count && matched.Count < maxCount; i++)
                    {
                        int idx = list[i];
                        if (typeFilter == null || typeFilter.Contains((ClassIDType)_classIds[idx]))
                        {
                            matched.Add(idx);
                        }
                    }
                }

                return matched.Count == 0 ? Array.Empty<int>() : matched.ToArray();
            }
        }

        public int[] DrainPendingIndices(int maxCount = int.MaxValue)
        {
            if (maxCount <= 0)
            {
                return Array.Empty<int>();
            }

            lock (_syncRoot)
            {
                int toDrain = Math.Min(maxCount, _pendingCount);
                if (toDrain <= 0)
                {
                    return Array.Empty<int>();
                }

                int[] result = new int[toDrain];
                for (int i = 0; i < toDrain; i++)
                {
                    result[i] = DequeuePendingUnlocked();
                }

                return result;
            }
        }

        public bool TryDequeuePendingIndex(out int index)
        {
            lock (_syncRoot)
            {
                if (_pendingCount <= 0)
                {
                    index = -1;
                    return false;
                }

                index = DequeuePendingUnlocked();
                return true;
            }
        }

        public void Clear()
        {
            lock (_syncRoot)
            {
                BeginMutationUnlocked();
                try
                {
                    _count = 0;
                    _generation++;

                    _originIds = new int[DefaultInitialCapacity];
                    _pathIds = new long[DefaultInitialCapacity];
                    _byteStarts = new long[DefaultInitialCapacity];
                    _byteSizes = new long[DefaultInitialCapacity];
                    _classIds = new int[DefaultInitialCapacity];
                    _nameIds = new int[DefaultInitialCapacity];
                    _containerDirIds = new int[DefaultInitialCapacity];
                    _containerLeafIds = new int[DefaultInitialCapacity];
                    _containerPriorities = null;

                    _origins.Clear();
                    _origins.TrimExcess();
                    _origins.Add(SourceOriginRecord.Empty);
                    _keyOriginIdByPrefix.Clear();
                    _keyOriginIdByPrefix.TrimExcess();
                    _originIdByTuple.Clear();
                    _originIdByTuple.TrimExcess();
                    _lastOrigin = SourceOriginRecord.Empty;

                    _stringPool.Clear();
                    _containerPathTable.Clear();
                    _indexByKey.Clear();
                    _indexByKey.TrimExcess();

                    _indicesByOriginId.Clear();
                    _indicesByOriginId.TrimExcess();
                    _indicesByOriginId.Add(new List<int>(0));
                    _originIdsByFileName.Clear();
                    _originIdsByFileName.TrimExcess();

                    _pendingQueue = new int[DefaultInitialCapacity];
                    _pendingHead = 0;
                    _pendingTail = 0;
                    _pendingCount = 0;

                    _sourceFileByOriginId = null;
                    _sourceFilesByIndex = null;
                    _realObjectsByIndex = null;
                    _tagsByIndex = null;
                    _customUniqueIdsByIndex = null;
                    _indexByCustomUniqueId = null;
                    _pathIdBuckets = null;
                    _pathIdNext = null;
                    _indicesByClass = null;
                    Volatile.Write(ref _publishedPathIdIndex, null);
                    Volatile.Write(ref _publishedClassIndex, null);
                    _originsSnapshot = _origins.ToArray();
                }
                finally
                {
                    EndMutationUnlocked();
                }
            }
        }

        public long EstimateMemoryBytes()
        {
            lock (_syncRoot)
            {
                long bytes = 0;
                bytes += (long)_originIds.Length * sizeof(int);
                bytes += (long)_pathIds.Length * sizeof(long);
                bytes += (long)_byteStarts.Length * sizeof(long);
                bytes += (long)_byteSizes.Length * sizeof(long);
                bytes += (long)_classIds.Length * sizeof(int);
                bytes += (long)_nameIds.Length * sizeof(int);
                bytes += (long)_containerDirIds.Length * sizeof(int);
                bytes += (long)_containerLeafIds.Length * sizeof(int);
                bytes += _containerPriorities?.Length ?? 0;

                bytes += _stringPool.EstimateMemoryBytes();
                bytes += _containerPathTable.EstimateMemoryBytes();
                bytes += EstimateDictionaryBytes(_indexByKey.Count, entryBytes: 24);
                bytes += (long)_pendingQueue.Length * sizeof(int);

                bytes += (long)_origins.Capacity * IntPtr.Size;
                for (int i = 1; i < _origins.Count; i++)
                {
                    SourceOriginRecord o = _origins[i];
                    bytes += 96
                        + (o.SerializedFileName.Length + o.OriginalPath.Length + o.SourceHash.Length + o.UnityVersion.Length + o.UniqueIdFileName.Length + o.UniqueIdPrefix.Length) * (long)sizeof(char)
                        + o.UniqueIdPrefixUtf8.Length;
                }

                bytes += EstimateDictionaryBytes(_keyOriginIdByPrefix.Count, entryBytes: 20);
                foreach (var key in _keyOriginIdByPrefix.Keys)
                {
                    bytes += 24 + (long)key.Length * sizeof(char);
                }

                bytes += EstimateDictionaryBytes(_originIdByTuple.Count, entryBytes: 48);

                bytes += (long)_indicesByOriginId.Capacity * IntPtr.Size;
                for (int i = 0; i < _indicesByOriginId.Count; i++)
                {
                    bytes += 32 + (long)_indicesByOriginId[i].Capacity * sizeof(int);
                }

                bytes += EstimateDictionaryBytes(_originIdsByFileName.Count, entryBytes: 20);
                foreach (var kvp in _originIdsByFileName)
                {
                    bytes += 24 + (long)kvp.Key.Length * sizeof(char);
                    bytes += 32 + (long)kvp.Value.Capacity * sizeof(int);
                }

                if (_sourceFileByOriginId != null)
                {
                    bytes += EstimateDictionaryBytes(_sourceFileByOriginId.Count, entryBytes: 20);
                }

                if (_sourceFilesByIndex != null)
                {
                    bytes += EstimateDictionaryBytes(_sourceFilesByIndex.Count, entryBytes: 20);
                }

                if (_realObjectsByIndex != null)
                {
                    bytes += EstimateDictionaryBytes(_realObjectsByIndex.Count, entryBytes: 20);
                }

                if (_tagsByIndex != null)
                {
                    bytes += EstimateDictionaryBytes(_tagsByIndex.Count, entryBytes: 20);
                }

                if (_customUniqueIdsByIndex != null)
                {
                    bytes += EstimateDictionaryBytes(_customUniqueIdsByIndex.Count, entryBytes: 20);
                    foreach (var uid in _customUniqueIdsByIndex.Values)
                    {
                        bytes += 24 + (long)uid.Length * sizeof(char);
                    }
                }

                if (_indexByCustomUniqueId != null)
                {
                    bytes += EstimateDictionaryBytes(_indexByCustomUniqueId.Count, entryBytes: 20);
                }

                if (_pathIdBuckets != null && _pathIdBuckets.Length > 0)
                {
                    bytes += 24 + (long)_pathIdBuckets.Length * sizeof(int);
                }

                if (_pathIdNext != null && _pathIdNext.Length > 0)
                {
                    bytes += 24 + (long)_pathIdNext.Length * sizeof(int);
                }

                if (_indicesByClass != null)
                {
                    bytes += EstimateDictionaryBytes(_indicesByClass.Count, entryBytes: 16);
                    foreach (var arr in _indicesByClass.Values)
                    {
                        bytes += 24 + (long)arr.Length * sizeof(int);
                    }
                }

                return bytes;
            }
        }

        private static long EstimateDictionaryBytes(int count, int entryBytes)
        {
            if (count <= 0)
            {
                return 0;
            }

            return 64 + (long)count * (entryBytes + sizeof(int));
        }

        // Internal write-through mutators called by Arena-bound AssetHandle instances

        internal void SetName(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                int newNameId = _stringPool.GetOrAdd((value ?? string.Empty).AsSpan());
                if (_nameIds[index] != newNameId)
                {
                    BeginMutationUnlocked();
                    try
                    {
                        Volatile.Write(ref _nameIds[index], newNameId);
                    }
                    finally
                    {
                        EndMutationUnlocked();
                    }
                }
            }
        }

        internal void SetContainer(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                SplitAndInternContainerUnlocked((value ?? string.Empty).AsSpan(), out int dirId, out int leafId);
                bool priorityChanged = _containerPriorities != null && _containerPriorities[index] != 0;
                if (_containerDirIds[index] != dirId || _containerLeafIds[index] != leafId || priorityChanged)
                {
                    BeginMutationUnlocked();
                    try
                    {
                        Volatile.Write(ref _containerDirIds[index], dirId);
                        Volatile.Write(ref _containerLeafIds[index], leafId);
                        if (_containerPriorities != null)
                        {
                            _containerPriorities[index] = 0;
                        }
                    }
                    finally
                    {
                        EndMutationUnlocked();
                    }
                }
            }
        }

        internal void SetType(int index, ClassIDType value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                int target = (int)value;
                if (_classIds[index] != target)
                {
                    BeginMutationUnlocked();
                    try
                    {
                        Volatile.Write(ref _classIds[index], target);
                        _indicesByClass = null;
                        Volatile.Write(ref _publishedClassIndex, null);
                    }
                    finally
                    {
                        EndMutationUnlocked();
                    }
                }
            }
        }

        internal void SetPathId(int index, long value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                long oldPathId = _pathIds[index];
                if (oldPathId == value) return;

                BeginMutationUnlocked();
                try
                {
                    SourceOriginRecord origin = _origins[_originIds[index]];
                    if (_customUniqueIdsByIndex == null || !_customUniqueIdsByIndex.ContainsKey(index))
                    {
                        var oldKey = new AssetHandleKey(origin.KeyOriginId, oldPathId);
                        if (_indexByKey.TryGetValue(oldKey, out int existing) && existing == index)
                        {
                            _indexByKey.Remove(oldKey);
                        }
                        _indexByKey[new AssetHandleKey(origin.KeyOriginId, value)] = index;
                    }

                    Volatile.Write(ref _pathIds[index], value);
                    _pathIdBuckets = null;
                    _pathIdNext = null;
                    Volatile.Write(ref _publishedPathIdIndex, null);
                }
                finally
                {
                    EndMutationUnlocked();
                }
            }
        }

        internal void SetByteStart(int index, long value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                if (_byteStarts[index] != value)
                {
                    BeginMutationUnlocked();
                    try
                    {
                        Volatile.Write(ref _byteStarts[index], value);
                    }
                    finally
                    {
                        EndMutationUnlocked();
                    }
                }
            }
        }

        internal void SetByteSize(int index, long value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                if (_byteSizes[index] != value)
                {
                    BeginMutationUnlocked();
                    try
                    {
                        Volatile.Write(ref _byteSizes[index], value);
                    }
                    finally
                    {
                        EndMutationUnlocked();
                    }
                }
            }
        }

        internal void SetOriginalPath(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                string newPath = value ?? string.Empty;
                SourceOriginRecord current = _origins[_originIds[index]];
                if (string.Equals(current.OriginalPath, newPath, StringComparison.Ordinal))
                {
                    return;
                }

                SourceOriginRecord updated = GetOrAddOriginUnlocked(
                    current.SerializedFileName,
                    newPath,
                    current.SourceHash,
                    current.UnityVersion,
                    current.UniqueIdFileName,
                    current.UniqueIdPrefix);

                MoveIndexOriginUnlocked(index, current.OriginId, updated.OriginId);
            }
        }

        internal void SetSerializedFileName(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                string newFile = value ?? string.Empty;
                SourceOriginRecord current = _origins[_originIds[index]];
                if (string.Equals(current.SerializedFileName, newFile, StringComparison.Ordinal))
                {
                    return;
                }

                SourceOriginRecord updated = GetOrAddOriginUnlocked(
                    newFile,
                    current.OriginalPath,
                    current.SourceHash,
                    current.UnityVersion,
                    current.UniqueIdFileName,
                    current.UniqueIdPrefix);

                MoveIndexOriginUnlocked(index, current.OriginId, updated.OriginId);
            }
        }

        internal void SetUnityVersion(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                string newVer = value ?? string.Empty;
                SourceOriginRecord current = _origins[_originIds[index]];
                if (string.Equals(current.UnityVersion, newVer, StringComparison.Ordinal))
                {
                    return;
                }

                SourceOriginRecord updated = GetOrAddOriginUnlocked(
                    current.SerializedFileName,
                    current.OriginalPath,
                    current.SourceHash,
                    newVer,
                    current.UniqueIdFileName,
                    current.UniqueIdPrefix);

                MoveIndexOriginUnlocked(index, current.OriginId, updated.OriginId);
            }
        }

        internal void SetUniqueId(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                BeginMutationUnlocked();
                try
                {
                    string newUid = value ?? string.Empty;
                    if (_customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out string? oldCustom))
                    {
                        _indexByCustomUniqueId?.Remove(oldCustom);
                        _customUniqueIdsByIndex.Remove(index);
                    }

                    SourceOriginRecord current = _origins[_originIds[index]];
                    var oldKey = new AssetHandleKey(current.KeyOriginId, _pathIds[index]);
                    if (_indexByKey.TryGetValue(oldKey, out int existing) && existing == index)
                    {
                        _indexByKey.Remove(oldKey);
                    }

                    if (AssetHandleKey.TryParseUniqueIdWithPrefix(
                        newUid.AsSpan(),
                        out _,
                        out ReadOnlySpan<char> fileNameSpan,
                        out ReadOnlySpan<char> hashSpan,
                        out long parsedPathId,
                        out bool isCanonicalPathId) && isCanonicalPathId)
                    {
                        string fn = fileNameSpan.ToString();
                        string sh = hashSpan.ToString();
                        SourceOriginRecord updated = GetOrAddOriginUnlocked(
                            current.SerializedFileName,
                            current.OriginalPath,
                            sh,
                            current.UnityVersion,
                            fn,
                            uniqueIdPrefix: null);

                        MoveIndexOriginUnlocked(index, current.OriginId, updated.OriginId);
                        _indexByKey[new AssetHandleKey(updated.KeyOriginId, parsedPathId)] = index;
                        if (parsedPathId != _pathIds[index])
                        {
                            (_customUniqueIdsByIndex ??= new Dictionary<int, string>())[index] = newUid;
                            (_indexByCustomUniqueId ??= new Dictionary<string, int>(StringComparer.Ordinal))[newUid] = index;
                        }
                    }
                    else
                    {
                        (_customUniqueIdsByIndex ??= new Dictionary<int, string>())[index] = newUid;
                        (_indexByCustomUniqueId ??= new Dictionary<string, int>(StringComparer.Ordinal))[newUid] = index;
                        int syntheticKeyOriginId = GetOrAddKeyOriginIdUnlocked(newUid);
                        _indexByKey[new AssetHandleKey(syntheticKeyOriginId, _pathIds[index])] = index;
                    }
                }
                finally
                {
                    EndMutationUnlocked();
                }
            }
        }

        internal void SetSourceFile(int index, SerializedFile? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                int originId = _originIds[index];
                SerializedFile? originFile = null;
                bool hasOriginFile = _sourceFileByOriginId != null && _sourceFileByOriginId.TryGetValue(originId, out originFile);

                if (ReferenceEquals(value, originFile))
                {
                    if (_sourceFilesByIndex != null && _sourceFilesByIndex.ContainsKey(index))
                    {
                        BeginMutationUnlocked();
                        try
                        {
                            _sourceFilesByIndex.Remove(index);
                            if (_sourceFilesByIndex.Count == 0)
                            {
                                _sourceFilesByIndex = null;
                            }
                        }
                        finally
                        {
                            EndMutationUnlocked();
                        }
                    }
                    return;
                }

                if (value != null || hasOriginFile)
                {
                    SerializedFile? prev = null;
                    bool existed = _sourceFilesByIndex != null && _sourceFilesByIndex.TryGetValue(index, out prev);
                    if (!existed || !ReferenceEquals(prev, value))
                    {
                        BeginMutationUnlocked();
                        try
                        {
                            (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[index] = value;
                        }
                        finally
                        {
                            EndMutationUnlocked();
                        }
                    }
                }
                else if (_sourceFilesByIndex != null && _sourceFilesByIndex.ContainsKey(index))
                {
                    BeginMutationUnlocked();
                    try
                    {
                        _sourceFilesByIndex.Remove(index);
                        if (_sourceFilesByIndex.Count == 0)
                        {
                            _sourceFilesByIndex = null;
                        }
                    }
                    finally
                    {
                        EndMutationUnlocked();
                    }
                }
            }
        }

        internal void SetRealObject(int index, Object? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                if (value != null)
                {
                    (_realObjectsByIndex ??= new Dictionary<int, Object>())[index] = value;
                }
                else if (_realObjectsByIndex != null)
                {
                    _realObjectsByIndex.Remove(index);
                    if (_realObjectsByIndex.Count == 0)
                    {
                        _realObjectsByIndex = null;
                    }
                }
            }
        }

        internal void SetTag(int index, object? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                if (value != null)
                {
                    (_tagsByIndex ??= new Dictionary<int, object>())[index] = value;
                }
                else if (_tagsByIndex != null)
                {
                    _tagsByIndex.Remove(index);
                    if (_tagsByIndex.Count == 0)
                    {
                        _tagsByIndex = null;
                    }
                }
            }
        }

        // Draining pending handles must not expose records whose container metadata is still being resolved.
        internal void PublishBatch(Action publish)
        {
            lock (_syncRoot)
            {
                _writeBatchDepth++;
                BeginMutationUnlocked(bumpLogicalVersion: false);
                try
                {
                    publish();
                }
                finally
                {
                    _writeBatchDepth--;
                    bool shouldPublish = _writeBatchDepth > 0 || _snapshotDirtyInBatch || _seqlockLogicalMutationPending;
                    if (_writeBatchDepth == 0)
                    {
                        _snapshotDirtyInBatch = false;
                    }

                    EndMutationUnlocked(shouldPublish);
                }
            }
        }

        public void ReserveSourceRows(int count)
        {
            lock (_syncRoot)
            {
                ReserveSourceRowsUnlocked(count);
            }
        }

        private void ReserveSourceRowsUnlocked(int count)
        {
            if (count > _originIds.Length)
            {
                EnsureRowCapacityUnlocked(count);
                _indexByKey.EnsureCapacity(count);
            }
        }

        private int InternUnnamedAsset(ClassIDType type, long pathId)
        {
            Span<char> buffer = stackalloc char[128];
            return buffer.TryWrite($"Unnamed_{type}_{pathId}", out int written)
                ? _stringPool.GetOrAdd(buffer[..written])
                : _stringPool.GetOrAdd($"Unnamed_{type}_{pathId}");
        }

        internal int AddCanonicalRecord(
            AssetHandleOrigin handleOrigin,
            long pathId,
            ClassIDType type,
            long byteStart,
            long byteSize,
            ReadOnlySpan<byte> utf8Name,
            SerializedFile? sourceFile = null)
        {
            lock (_syncRoot)
            {
                SourceOriginRecord origin = GetOrAddOriginUnlocked(
                    handleOrigin.SerializedFileName,
                    handleOrigin.OriginalPath,
                    handleOrigin.SourceHash,
                    handleOrigin.UnityVersion,
                    handleOrigin.UniqueIdFileName,
                    handleOrigin.UniqueIdPrefix);

                var key = new AssetHandleKey(origin.KeyOriginId, pathId);
                return UpsertRecordUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    utf8Name.IsEmpty ? InternUnnamedAsset(type, pathId) : _stringPool.GetOrAddUtf8(utf8Name),
                    ReadOnlySpan<char>.Empty,
                    sourceFile,
                    realObject: null,
                    tag: null,
                    customUniqueId: null,
                    preserveIndexedRow: true);
            }
        }

        internal bool ApplyContainer(AssetHandleKey key, AssetContainerPath container)
        {
            lock (_syncRoot)
            {
                return ApplyContainerUnlocked(key, container);
            }
        }

        private bool ApplyContainerUnlocked(AssetHandleKey key, AssetContainerPath container)
        {
            if (!_indexByKey.TryGetValue(key, out var index))
            {
                return false;
            }

            var priority = _containerPriorities != null ? _containerPriorities[index] : (byte)0;
            if (!container.IsPreferredTo(priority, priority == container.Priority
                ? _containerPathTable.GetConcatenatedString(
                    _containerDirIds[index],
                    _stringPool.GetValidUtf8Span(_containerLeafIds[index]))
                : null))
            {
                return true;
            }

            SplitAndInternContainerUnlocked(container.Path.AsSpan(), out int dirId, out int leafId);
            BeginMutationUnlocked();
            try
            {
                Volatile.Write(ref _containerDirIds[index], dirId);
                Volatile.Write(ref _containerLeafIds[index], leafId);
                if (container.Priority != 0)
                {
                    (_containerPriorities ??= new byte[_originIds.Length])[index] = container.Priority;
                }
                else if (_containerPriorities != null)
                {
                    _containerPriorities[index] = 0;
                }

                if ((ClassIDType)_classIds[index] == ClassIDType.Material)
                {
                    int nameId = _nameIds[index];
                    if (_stringPool.GetUtf8Length(nameId) == 0
                        || _stringPool.StartsWithAsciiOrdinal(nameId, "Unnamed_Material_"u8))
                    {
                        ReadOnlySpan<char> matName = System.IO.Path.GetFileNameWithoutExtension(container.Path.AsSpan());
                        if (!matName.IsEmpty)
                        {
                            Volatile.Write(ref _nameIds[index], _stringPool.GetOrAdd(matName));
                        }
                    }
                }
            }
            finally
            {
                EndMutationUnlocked();
            }

            return true;
        }

        internal AssetContainerOrigin[] GetContainerOrigins(string serializedFileName)
        {
            lock (_syncRoot)
            {
                if (!_originIdsByFileName.TryGetValue(serializedFileName, out var ids))
                {
                    return Array.Empty<AssetContainerOrigin>();
                }

                var result = new AssetContainerOrigin[ids.Count];
                for (int i = 0; i < ids.Count; i++)
                {
                    var origin = _origins[ids[i]];
                    result[i] = new AssetContainerOrigin(origin.KeyOriginId, origin.OriginalPath);
                }
                return result;
            }
        }

        public string[] GetUniqueOriginPathsForFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return Array.Empty<string>();
            }

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(fileName, out List<int>? originIds)
                    || originIds == null
                    || originIds.Count == 0)
                {
                    return Array.Empty<string>();
                }

                string? first = null;
                List<string>? multiple = null;
                HashSet<string>? seen = null;
                for (int i = 0; i < originIds.Count; i++)
                {
                    string candidate = _origins[originIds[i]].OriginalPath;
                    if (string.IsNullOrEmpty(candidate))
                    {
                        continue;
                    }

                    if (first == null)
                    {
                        first = candidate;
                        continue;
                    }

                    if (multiple == null)
                    {
                        if (string.Equals(first, candidate, pathComparison))
                        {
                            continue;
                        }

                        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                        seen = new HashSet<string>(comparer) { first, candidate };
                        multiple = new List<string>(2) { first, candidate };
                        continue;
                    }

                    if (seen!.Add(candidate))
                    {
                        multiple.Add(candidate);
                    }
                }

                if (first == null)
                {
                    return Array.Empty<string>();
                }

                return multiple != null ? multiple.ToArray() : new[] { first };
            }
        }

        public bool TryGetSourcePath(string fileName, string? sourcePath, string? externalPath, out string? path)
        {
            path = null;
            string? singleCandidate = null;
            string[]? pooledCandidates = null;
            int candidateCount = 0;

            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(fileName, out var ids) || ids == null) return false;
                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    foreach (var id in ids)
                    {
                        var candidate = _origins[id].OriginalPath;
                        if (string.IsNullOrEmpty(candidate))
                            continue;
                        if (path != null && !string.Equals(path, candidate, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        {
                            path = null;
                            return false;
                        }
                        path = candidate;
                    }
                    return path != null;
                }

                foreach (var id in ids)
                {
                    var candidate = _origins[id].OriginalPath;
                    if (string.IsNullOrEmpty(candidate))
                        continue;
                    if (candidateCount == 0)
                    {
                        singleCandidate = candidate;
                    }
                    else
                    {
                        if (pooledCandidates == null)
                        {
                            pooledCandidates = ArrayPool<string>.Shared.Rent(ids.Count);
                            pooledCandidates[0] = singleCandidate!;
                        }
                        pooledCandidates[candidateCount] = candidate;
                    }
                    candidateCount++;
                }
            }

            if (candidateCount == 0)
                return false;

            if (candidateCount == 1)
            {
                if (UnityPlayerScope.MatchesReference(sourcePath, externalPath, singleCandidate))
                {
                    path = singleCandidate;
                    return true;
                }
                return false;
            }

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            try
            {
                for (int i = 0; i < candidateCount; i++)
                {
                    var candidate = pooledCandidates![i];
                    if (!UnityPlayerScope.MatchesReference(sourcePath, externalPath, candidate))
                        continue;
                    if (path != null && !string.Equals(path, candidate, pathComparison))
                    {
                        path = null;
                        return false;
                    }
                    path = candidate;
                }
                return path != null;
            }
            finally
            {
                ArrayPool<string>.Shared.Return(pooledCandidates!, clearArray: true);
            }
        }

        internal bool TryGetIndexByFileNameAndPathId(string? fileName, long pathId, out int index) =>
            TryGetIndexForReference(null, null, fileName, pathId, out index);

        internal bool TryGetIndexForReference(string? sourcePath, string? externalPath, string? fileName, long pathId, out int index)
        {
            index = -1;
            string? singleOriginPath = null;
            int singleCandidate = -1;
            (string OriginalPath, int Candidate)[]? pooledCandidates = null;
            int candidateCount = 0;

            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(fileName, out var originIds) || originIds == null)
                    return false;

                if (string.IsNullOrWhiteSpace(sourcePath))
                {
                    foreach (int id in originIds)
                    {
                        SourceOriginRecord origin = _origins[id];
                        if (!_indexByKey.TryGetValue(new AssetHandleKey(origin.KeyOriginId, pathId), out int candidate))
                            continue;
                        if (index >= 0 && index != candidate)
                        {
                            index = -1;
                            return false;
                        }
                        index = candidate;
                    }
                    return index >= 0;
                }

                foreach (int id in originIds)
                {
                    SourceOriginRecord origin = _origins[id];
                    if (!_indexByKey.TryGetValue(new AssetHandleKey(origin.KeyOriginId, pathId), out int candidate))
                        continue;
                    if (candidateCount == 0)
                    {
                        singleOriginPath = origin.OriginalPath;
                        singleCandidate = candidate;
                    }
                    else
                    {
                        if (pooledCandidates == null)
                        {
                            pooledCandidates = ArrayPool<(string OriginalPath, int Candidate)>.Shared.Rent(originIds.Count);
                            pooledCandidates[0] = (singleOriginPath!, singleCandidate);
                        }
                        pooledCandidates[candidateCount] = (origin.OriginalPath, candidate);
                    }
                    candidateCount++;
                }
            }

            if (candidateCount == 0)
                return false;

            if (candidateCount == 1)
            {
                if (UnityPlayerScope.MatchesReference(sourcePath, externalPath, singleOriginPath))
                {
                    index = singleCandidate;
                    return true;
                }
                return false;
            }

            try
            {
                for (int i = 0; i < candidateCount; i++)
                {
                    var item = pooledCandidates![i];
                    if (!UnityPlayerScope.MatchesReference(sourcePath, externalPath, item.OriginalPath))
                        continue;
                    if (index >= 0 && index != item.Candidate)
                    {
                        index = -1;
                        return false;
                    }
                    index = item.Candidate;
                }
                return index >= 0;
            }
            finally
            {
                ArrayPool<(string OriginalPath, int Candidate)>.Shared.Return(pooledCandidates!, clearArray: true);
            }
        }

        internal bool TryBindCachedSourceFile(
            SerializedFile? assetsFile,
            bool attachSourceFile,
            Func<string?, string?, bool> isSameSource)
        {
            if (assetsFile == null || string.IsNullOrWhiteSpace(assetsFile.fileName))
            {
                return false;
            }

            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(assetsFile.fileName, out List<int>? originIds) || originIds == null || originIds.Count == 0)
                {
                    return false;
                }

                bool hasCompleteOrigin = false;
                int originCount = originIds.Count;
                for (int o = 0; o < originCount; o++)
                {
                    int originId = originIds[o];
                    SourceOriginRecord current = _origins[originId];
                    List<int> indices = _indicesByOriginId[originId];
                    if (indices.Count == 0)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(current.OriginalPath)
                        && !isSameSource(current.OriginalPath, assetsFile.originalPath))
                    {
                        continue;
                    }

                    int effectiveOriginId = originId;
                    if (string.IsNullOrEmpty(current.OriginalPath) && !string.IsNullOrEmpty(assetsFile.originalPath))
                    {
                        SourceOriginRecord updated = GetOrAddOriginUnlocked(
                            current.SerializedFileName,
                            assetsFile.originalPath,
                            current.SourceHash,
                            current.UnityVersion,
                            current.UniqueIdFileName,
                            current.UniqueIdPrefix);
                        if (updated.OriginId != originId)
                        {
                            MoveAllIndicesOriginUnlocked(originId, updated.OriginId);
                            effectiveOriginId = updated.OriginId;
                            indices = _indicesByOriginId[effectiveOriginId];
                        }
                    }

                    // Stop-and-keep can leave just a prefix. Bind it for existing handles, but
                    // only skip decoding when this source covers the whole object table.
                    hasCompleteOrigin |= indices.Count >= assetsFile.m_Objects.Count;
                    if (attachSourceFile)
                    {
                        var originMap = _sourceFileByOriginId ??= new Dictionary<int, SerializedFile>();
                        bool hadPrev = originMap.TryGetValue(effectiveOriginId, out SerializedFile? prevOriginSf);
                        originMap[effectiveOriginId] = assetsFile;
                        bool changed = !hadPrev || !ReferenceEquals(prevOriginSf, assetsFile);
                        if (_sourceFilesByIndex != null && _sourceFilesByIndex.Count > 0)
                        {
                            for (int i = 0; i < indices.Count; i++)
                            {
                                if (_sourceFilesByIndex.Remove(indices[i]))
                                {
                                    changed = true;
                                }
                            }
                            if (_sourceFilesByIndex.Count == 0)
                            {
                                _sourceFilesByIndex = null;
                            }
                        }
                        if (changed)
                        {
                            BeginMutationUnlocked();
                            EndMutationUnlocked();
                        }
                    }
                }

                return hasCompleteOrigin;
            }
        }

        internal void DetachSourceFile(SerializedFile? assetsFile)
        {
            if (assetsFile == null || string.IsNullOrWhiteSpace(assetsFile.fileName))
            {
                return;
            }

            List<IAssetHandleTag>? tagsToClear = null;
            lock (_syncRoot)
            {
                if (!TryGetOriginIdsForFileNameUnlocked(assetsFile.fileName, out List<int>? originIds) || originIds == null || originIds.Count == 0)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(assetsFile.originalPath))
                {
                    int originCount = originIds.Count;
                    for (int o = 0; o < originCount; o++)
                    {
                        int originId = originIds[o];
                        SourceOriginRecord current = _origins[originId];
                        if (string.IsNullOrEmpty(current.OriginalPath))
                        {
                            List<int> indices = _indicesByOriginId[originId];
                            if (indices.Count > 0)
                            {
                                SourceOriginRecord updated = GetOrAddOriginUnlocked(
                                    current.SerializedFileName,
                                    assetsFile.originalPath,
                                    current.SourceHash,
                                    current.UnityVersion,
                                    current.UniqueIdFileName,
                                    current.UniqueIdPrefix);
                                if (updated.OriginId != originId)
                                {
                                    MoveAllIndicesOriginUnlocked(originId, updated.OriginId);
                                }
                            }
                        }
                    }
                }

                if (_sourceFileByOriginId == null && _sourceFilesByIndex == null && _realObjectsByIndex == null)
                {
                    return;
                }

                HashSet<int>? detachedOriginIds = null;
                bool sourceFileChanged = false;
                for (int o = 0; o < originIds.Count; o++)
                {
                    int oid = originIds[o];
                    bool originDetached = false;
                    if (_sourceFileByOriginId != null
                        && _sourceFileByOriginId.TryGetValue(oid, out SerializedFile? originSf)
                        && ReferenceEquals(originSf, assetsFile))
                    {
                        _sourceFileByOriginId.Remove(oid);
                        originDetached = true;
                        sourceFileChanged = true;
                        (detachedOriginIds ??= new HashSet<int>()).Add(oid);
                    }

                    bool hasPerIndexState = _sourceFilesByIndex != null || _realObjectsByIndex != null;
                    if (!hasPerIndexState)
                    {
                        continue;
                    }

                    List<int> indices = _indicesByOriginId[oid];
                    for (int i = 0; i < indices.Count; i++)
                    {
                        int index = indices[i];
                        bool matchedSource = originDetached;
                        if (_sourceFilesByIndex != null
                            && _sourceFilesByIndex.TryGetValue(index, out SerializedFile? sf))
                        {
                            if (ReferenceEquals(sf, assetsFile))
                            {
                                _sourceFilesByIndex.Remove(index);
                                sourceFileChanged = true;
                                matchedSource = true;
                            }
                            else if (originDetached && sf == null)
                            {
                                // Explicit null override is now redundant after removing the origin binding,
                                // but this index did not belong to assetsFile so do not clear its RealObject/tag.
                                _sourceFilesByIndex.Remove(index);
                                sourceFileChanged = true;
                                matchedSource = false;
                            }
                            else if (originDetached)
                            {
                                // Explicit per-index override pointing to a different SerializedFile.
                                matchedSource = false;
                            }
                        }

                        if (_realObjectsByIndex != null
                            && _realObjectsByIndex.TryGetValue(index, out Object? realObj)
                            && (matchedSource || ReferenceEquals(realObj?.assetsFile, assetsFile)))
                        {
                            _realObjectsByIndex.Remove(index);
                            matchedSource = true;
                        }

                        if (matchedSource
                            && _tagsByIndex != null
                            && _tagsByIndex.TryGetValue(index, out object? tagObj)
                            && tagObj is IAssetHandleTag tag)
                        {
                            (tagsToClear ??= new List<IAssetHandleTag>()).Add(tag);
                        }
                    }
                }

                if (detachedOriginIds != null
                    && _sourceFilesByIndex == null
                    && _realObjectsByIndex == null
                    && _tagsByIndex != null
                    && _tagsByIndex.Count > 0)
                {
                    foreach (var pair in _tagsByIndex)
                    {
                        if (detachedOriginIds.Contains(_originIds[pair.Key]) && pair.Value is IAssetHandleTag tag)
                        {
                            (tagsToClear ??= new List<IAssetHandleTag>()).Add(tag);
                        }
                    }
                }

                if (_sourceFileByOriginId != null && _sourceFileByOriginId.Count == 0)
                {
                    _sourceFileByOriginId = null;
                }

                if (_sourceFilesByIndex != null && _sourceFilesByIndex.Count == 0)
                {
                    _sourceFilesByIndex = null;
                }

                if (_realObjectsByIndex != null && _realObjectsByIndex.Count == 0)
                {
                    _realObjectsByIndex = null;
                }

                if (sourceFileChanged)
                {
                    BeginMutationUnlocked();
                    EndMutationUnlocked();
                }
            }

            if (tagsToClear != null)
            {
                for (int i = 0; i < tagsToClear.Count; i++)
                {
                    tagsToClear[i].ClearAsset();
                }
            }
        }

        /// <summary>
        /// Releases cached <see cref="Object"/> references belonging to <paramref name="assetsFile"/>
        /// while preserving index records and <see cref="SerializedFile"/> bindings for future re-hydration.
        /// </summary>
        public int ClearRealObjectsForSourceFile(SerializedFile? assetsFile)
        {
            if (assetsFile == null)
            {
                return 0;
            }

            int clearedCount = 0;
            List<IAssetHandleTag>? tagsToClear = null;
            lock (_syncRoot)
            {
                if (_realObjectsByIndex == null || _realObjectsByIndex.Count == 0)
                {
                    return 0;
                }

                List<int>? indicesToRemove = null;
                foreach (var pair in _realObjectsByIndex)
                {
                    if (ReferenceEquals(pair.Value?.assetsFile, assetsFile))
                    {
                        (indicesToRemove ??= new List<int>()).Add(pair.Key);
                    }
                }

                if (indicesToRemove == null)
                {
                    return 0;
                }

                clearedCount = indicesToRemove.Count;
                for (int i = 0; i < indicesToRemove.Count; i++)
                {
                    int index = indicesToRemove[i];
                    _realObjectsByIndex.Remove(index);
                    if (_tagsByIndex != null
                        && _tagsByIndex.TryGetValue(index, out object? tagObj)
                        && tagObj is IAssetHandleTag tag)
                    {
                        (tagsToClear ??= new List<IAssetHandleTag>()).Add(tag);
                    }
                }

                if (_realObjectsByIndex.Count == 0)
                {
                    _realObjectsByIndex = null;
                }
            }

            if (tagsToClear != null)
            {
                for (int i = 0; i < tagsToClear.Count; i++)
                {
                    tagsToClear[i].ClearAsset();
                }
            }

            return clearedCount;
        }

        /// <summary>
        /// Scans the arena's primitive columns grouped by origin without allocating
        /// <see cref="AssetHandle"/> objects, computing scene-discovery counts and optional
        /// best GameObject names, candidate MonoBehaviour names, and <c>.unity</c> container entries.
        /// </summary>
        public List<ArenaOriginSceneStats> CollectOriginSceneStats(
            Func<string, int>? scoreGameObjectName = null,
            Action<string, string>? onCandidateMonoBehaviour = null,
            Action<string, string, string>? onUnityContainer = null) =>
            CollectOriginSceneStatsWithPaths(scoreGameObjectName,
                onCandidateMonoBehaviour == null ? null : (file, _, name) => onCandidateMonoBehaviour(file, name),
                onUnityContainer);

        internal List<ArenaOriginSceneStats> CollectOriginSceneStatsWithPaths(
            Func<string, int>? scoreGameObjectName,
            Action<string, string, string>? onCandidateMonoBehaviour,
            Action<string, string, string>? onUnityContainer)
        {
            List<ArenaOriginSceneStats> stats;
            List<(string SerializedFileName, string OriginalPath, string Name)>? candidateMonoBehaviours = null;
            List<(string Container, string SerializedFileName, string OriginalPath)>? unityContainers = null;

            lock (_syncRoot)
            {
                int originTotal = _origins.Count;
                stats = new List<ArenaOriginSceneStats>(Math.Max(0, originTotal - 1));
                Dictionary<int, int>? goScoreByNameId = scoreGameObjectName != null ? new Dictionary<int, int>() : null;
                for (int originId = 1; originId < originTotal; originId++)
                {
                    List<int> indices = _indicesByOriginId[originId];
                    if (indices.Count == 0)
                    {
                        continue;
                    }

                    SourceOriginRecord origin = _origins[originId];
                    string sfName = origin.SerializedFileName;
                    string origPath = origin.OriginalPath;

                    int goCount = 0;
                    int rendererCount = 0;
                    bool hasRenderSettings = false;
                    bool hasSceneAsset = false;
                    bool hasBuildSettings = false;
                    int bestGoNameId = 0;
                    int bestGoScore = 0;
                    ulong bestGoPathRank = ulong.MaxValue;

                    HashSet<int>? seenMbNameIds = null;
                    bool collectPresets = onCandidateMonoBehaviour != null && !string.IsNullOrWhiteSpace(sfName);

                    for (int i = 0; i < indices.Count; i++)
                    {
                        int idx = indices[i];
                        var classId = (ClassIDType)_classIds[idx];
                        switch (classId)
                        {
                            case ClassIDType.GameObject:
                                goCount++;
                                if (goScoreByNameId != null)
                                {
                                    int nameId = _nameIds[idx];
                                    if (nameId > 0)
                                    {
                                        if (!goScoreByNameId.TryGetValue(nameId, out int baseScore))
                                        {
                                            if (_stringPool.GetUtf8Length(nameId) < 4
                                                || _stringPool.StartsWithTrimmedAsciiIgnoreCase(nameId, "Unnamed_"u8))
                                            {
                                                baseScore = 0;
                                            }
                                            else
                                            {
                                                baseScore = scoreGameObjectName!(_stringPool.GetString(nameId));
                                            }
                                            goScoreByNameId[nameId] = baseScore;
                                        }

                                        if (ArenaOriginSceneStats.TryPromoteName(
                                            _pathIds[idx], baseScore, ref bestGoScore, ref bestGoPathRank))
                                        {
                                            bestGoNameId = nameId;
                                        }
                                    }
                                }
                                break;
                            case ClassIDType.RenderSettings:
                                hasRenderSettings = true;
                                break;
                            case ClassIDType.SceneAsset:
                                hasSceneAsset = true;
                                break;
                            case ClassIDType.BuildSettings:
                                hasBuildSettings = true;
                                break;
                            case ClassIDType.MonoBehaviour:
                                if (collectPresets)
                                {
                                    int nameId = _nameIds[idx];
                                    if (nameId > 0
                                        && _stringPool.IsCandidatePresetName(nameId)
                                        && (seenMbNameIds ??= new HashSet<int>()).Add(nameId))
                                    {
                                        (candidateMonoBehaviours ??= new List<(string, string, string)>())
                                            .Add((sfName, origPath, _stringPool.GetString(nameId)));
                                    }
                                }
                                break;
                            default:
                                if (ArenaOriginSceneStats.IsGeometryRenderer(classId))
                                {
                                    rendererCount++;
                                }
                                break;
                        }

                        if (onUnityContainer != null)
                        {
                            int leafId = _containerLeafIds[idx];
                            if (leafId > 0 && _stringPool.EndsWithAsciiIgnoreCase(leafId, ".unity"u8))
                            {
                                string container = _containerPathTable.GetConcatenatedString(
                                    _containerDirIds[idx],
                                    _stringPool.GetValidUtf8Span(leafId));
                                (unityContainers ??= new List<(string, string, string)>())
                                    .Add((container, sfName, origPath));
                            }
                        }
                    }

                    string bestGoName = bestGoNameId > 0 ? _stringPool.GetString(bestGoNameId) : string.Empty;
                    stats.Add(new ArenaOriginSceneStats(
                        sfName,
                        origPath,
                        goCount,
                        rendererCount,
                        hasRenderSettings,
                        hasSceneAsset,
                        hasBuildSettings,
                        bestGoName,
                        bestGoScore,
                        bestGoPathRank));
                }
            }

            if (candidateMonoBehaviours != null && onCandidateMonoBehaviour != null)
            {
                for (int i = 0; i < candidateMonoBehaviours.Count; i++)
                {
                    var item = candidateMonoBehaviours[i];
                    onCandidateMonoBehaviour(item.SerializedFileName, item.OriginalPath, item.Name);
                }
            }

            if (unityContainers != null && onUnityContainer != null)
            {
                for (int i = 0; i < unityContainers.Count; i++)
                {
                    var item = unityContainers[i];
                    onUnityContainer(item.Container, item.SerializedFileName, item.OriginalPath);
                }
            }

            return stats;
        }

        // Private helpers (caller holds _syncRoot)

        private int UpsertCustomOrParsedUniqueIdUtf8Unlocked(
            string rawUniqueId,
            string serializedFileName,
            string originalPath,
            string unityVersion,
            long pathId,
            long byteStart,
            long byteSize,
            ClassIDType type,
            ReadOnlySpan<byte> utf8Name,
            ReadOnlySpan<byte> utf8Container,
            SerializedFile? sourceFile,
            Object? realObject,
            object? tag)
        {
            int nameId = utf8Name.IsEmpty ? 0 : _stringPool.GetOrAddUtf8(utf8Name);
            SplitAndInternContainerUtf8Unlocked(utf8Container, out int dirId, out int leafId);
            return UpsertCustomOrParsedUniqueIdPreInternedUnlocked(
                rawUniqueId,
                serializedFileName,
                originalPath,
                unityVersion,
                pathId,
                byteStart,
                byteSize,
                type,
                nameId,
                dirId,
                leafId,
                sourceFile,
                realObject,
                tag);
        }

        private int UpsertCustomOrParsedUniqueIdUnlocked(
            string rawUniqueId,
            string serializedFileName,
            string originalPath,
            string unityVersion,
            long pathId,
            long byteStart,
            long byteSize,
            ClassIDType type,
            ReadOnlySpan<char> name,
            ReadOnlySpan<char> container,
            SerializedFile? sourceFile,
            Object? realObject,
            object? tag)
        {
            int nameId = _stringPool.GetOrAdd(name);
            SplitAndInternContainerUnlocked(container, out int dirId, out int leafId);
            return UpsertCustomOrParsedUniqueIdPreInternedUnlocked(
                rawUniqueId,
                serializedFileName,
                originalPath,
                unityVersion,
                pathId,
                byteStart,
                byteSize,
                type,
                nameId,
                dirId,
                leafId,
                sourceFile,
                realObject,
                tag);
        }

        private int UpsertCustomOrParsedUniqueIdPreInternedUnlocked(
            string rawUniqueId,
            string serializedFileName,
            string originalPath,
            string unityVersion,
            long pathId,
            long byteStart,
            long byteSize,
            ClassIDType type,
            int nameId,
            int dirId,
            int leafId,
            SerializedFile? sourceFile,
            Object? realObject,
            object? tag)
        {
            if (AssetHandleKey.TryParseUniqueIdWithPrefix(
                rawUniqueId.AsSpan(),
                out _,
                out ReadOnlySpan<char> fileNameSpan,
                out ReadOnlySpan<char> sourceHashSpan,
                out long parsedPathId,
                out bool isCanonicalPathId) && isCanonicalPathId)
            {
                string fn = fileNameSpan.SequenceEqual(serializedFileName.AsSpan())
                    ? serializedFileName
                    : fileNameSpan.ToString();
                string sh = sourceHashSpan.ToString();

                SourceOriginRecord origin = GetOrAddOriginUnlocked(
                    serializedFileName,
                    originalPath,
                    sh,
                    unityVersion,
                    fn,
                    uniqueIdPrefix: null);

                var key = new AssetHandleKey(origin.KeyOriginId, parsedPathId);
                string? customUid = parsedPathId != pathId ? rawUniqueId : null;
                return UpsertRecordPreInternedUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    nameId,
                    dirId,
                    leafId,
                    sourceFile,
                    realObject,
                    tag,
                    customUid);
            }
            else
            {
                string uniqueIdFileName = string.IsNullOrWhiteSpace(serializedFileName) ? rawUniqueId : serializedFileName;
                SourceOriginRecord origin = GetOrAddOriginUnlocked(
                    serializedFileName,
                    originalPath,
                    sourceHash: string.Empty,
                    unityVersion,
                    uniqueIdFileName,
                    uniqueIdPrefix: rawUniqueId);

                var key = new AssetHandleKey(origin.KeyOriginId, pathId);
                return UpsertRecordPreInternedUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    nameId,
                    dirId,
                    leafId,
                    sourceFile,
                    realObject,
                    tag,
                    customUniqueId: rawUniqueId);
            }
        }

        private int UpsertRecordUnlocked(
            AssetHandleKey key,
            SourceOriginRecord origin,
            long pathId,
            long byteStart,
            long byteSize,
            ClassIDType type,
            int nameId,
            ReadOnlySpan<char> container,
            SerializedFile? sourceFile,
            Object? realObject,
            object? tag,
            string? customUniqueId,
            bool preserveIndexedRow = false)
        {
            SplitAndInternContainerUnlocked(container, out int dirId, out int leafId);
            return UpsertRecordPreInternedUnlocked(
                key,
                origin,
                pathId,
                byteStart,
                byteSize,
                type,
                nameId,
                dirId,
                leafId,
                sourceFile,
                realObject,
                tag,
                customUniqueId,
                preserveIndexedRow);
        }

        private int UpsertRecordPreInternedUnlocked(
            AssetHandleKey key,
            SourceOriginRecord origin,
            long pathId,
            long byteStart,
            long byteSize,
            ClassIDType type,
            int nameId,
            int dirId,
            int leafId,
            SerializedFile? sourceFile,
            Object? realObject,
            object? tag,
            string? customUniqueId,
            bool preserveIndexedRow = false)
        {

            int index;
            bool isExisting = false;
            if (!string.IsNullOrEmpty(customUniqueId)
                && _indexByCustomUniqueId != null
                && _indexByCustomUniqueId.TryGetValue(customUniqueId, out index))
            {
                isExisting = true;
                SourceOriginRecord oldOrigin = _origins[_originIds[index]];
                var oldKey = new AssetHandleKey(oldOrigin.KeyOriginId, _pathIds[index]);
                if (oldKey != key && _indexByKey.TryGetValue(oldKey, out int mappedIdx) && mappedIdx == index)
                {
                    _indexByKey.Remove(oldKey);
                }
                _indexByKey[key] = index;
            }
            else if (_indexByKey.TryGetValue(key, out index))
            {
                // Re-scanning a partial source must still read bundle/container metadata.
                // Leave already published rows and their pending notifications untouched.
                if (preserveIndexedRow && _originIds[index] == origin.OriginId
                    && _pathIds[index] == pathId && _classIds[index] == (int)type
                    && _byteStarts[index] == byteStart && _byteSizes[index] == byteSize
                    && (sourceFile == null || ReferenceEquals(GetEffectiveSourceFileUnlocked(index, origin.OriginId), sourceFile)))
                {
                    return index;
                }
                isExisting = true;
            }

            BeginMutationUnlocked();
            try
            {
                if (isExisting)
                {
                    int oldOriginId = _originIds[index];
                    if (oldOriginId != origin.OriginId)
                    {
                        MoveIndexOriginUnlocked(index, oldOriginId, origin.OriginId);
                    }
                }
                else
                {
                    index = _count;
                    EnsureRowCapacityUnlocked(index + 1);
                    _indexByKey[key] = index;
                    Volatile.Write(ref _originIds[index], origin.OriginId);
                    _indicesByOriginId[origin.OriginId].Add(index);
                }

                bool hadPathIdChange = isExisting && _pathIds[index] != pathId;
                bool hadClassChange = isExisting && _classIds[index] != (int)type;
                if (!isExisting || hadPathIdChange)
                {
                    _pathIdBuckets = null;
                    _pathIdNext = null;
                    Volatile.Write(ref _publishedPathIdIndex, null);
                }
                if (!isExisting || hadClassChange)
                {
                    _indicesByClass = null;
                    Volatile.Write(ref _publishedClassIndex, null);
                }

                Volatile.Write(ref _pathIds[index], pathId);
                Volatile.Write(ref _byteStarts[index], byteStart);
                Volatile.Write(ref _byteSizes[index], byteSize);
                Volatile.Write(ref _classIds[index], (int)type);
                Volatile.Write(ref _nameIds[index], nameId);
                Volatile.Write(ref _containerDirIds[index], dirId);
                Volatile.Write(ref _containerLeafIds[index], leafId);
                if (_containerPriorities != null)
                {
                    _containerPriorities[index] = 0;
                }

                if (!string.IsNullOrEmpty(customUniqueId))
                {
                    (_customUniqueIdsByIndex ??= new Dictionary<int, string>())[index] = customUniqueId;
                    (_indexByCustomUniqueId ??= new Dictionary<string, int>(StringComparer.Ordinal))[customUniqueId] = index;
                }
                else if (isExisting && _customUniqueIdsByIndex != null && _customUniqueIdsByIndex.TryGetValue(index, out string? oldCustom))
                {
                    _customUniqueIdsByIndex.Remove(index);
                    _indexByCustomUniqueId?.Remove(oldCustom);
                }

                if (sourceFile != null)
                {
                    if (_sourceFileByOriginId != null && _sourceFileByOriginId.TryGetValue(origin.OriginId, out var originSf))
                    {
                        if (ReferenceEquals(originSf, sourceFile))
                        {
                            RemoveSourceFileOverrideUnlocked(index);
                        }
                        else
                        {
                            (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[index] = sourceFile;
                        }
                    }
                    else
                    {
                        List<int> originIndices = _indicesByOriginId[origin.OriginId];
                        if (originIndices.Count == 1)
                        {
                            (_sourceFileByOriginId ??= new Dictionary<int, SerializedFile>())[origin.OriginId] = sourceFile;
                            RemoveSourceFileOverrideUnlocked(index);
                        }
                        else
                        {
                            (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[index] = sourceFile;
                            if (originIndices.Count <= 16)
                            {
                                int matchingCount = 0;
                                for (int i = 0; i < originIndices.Count; i++)
                                {
                                    if (_sourceFilesByIndex.TryGetValue(originIndices[i], out var existingSf)
                                        && ReferenceEquals(existingSf, sourceFile))
                                    {
                                        matchingCount++;
                                    }
                                }

                                if (matchingCount * 2 >= originIndices.Count)
                                {
                                    (_sourceFileByOriginId ??= new Dictionary<int, SerializedFile>())[origin.OriginId] = sourceFile;
                                    for (int i = 0; i < originIndices.Count; i++)
                                    {
                                        int originIdx = originIndices[i];
                                        if (_sourceFilesByIndex.TryGetValue(originIdx, out var existingSf))
                                        {
                                            if (ReferenceEquals(existingSf, sourceFile))
                                            {
                                                _sourceFilesByIndex.Remove(originIdx);
                                            }
                                        }
                                        else
                                        {
                                            _sourceFilesByIndex[originIdx] = null;
                                        }
                                    }

                                    if (_sourceFilesByIndex.Count == 0)
                                    {
                                        _sourceFilesByIndex = null;
                                    }
                                }
                            }
                        }
                    }
                }
                else if (_sourceFileByOriginId != null && _sourceFileByOriginId.ContainsKey(origin.OriginId))
                {
                    (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[index] = null;
                }
                else if (isExisting && _sourceFilesByIndex != null)
                {
                    RemoveSourceFileOverrideUnlocked(index);
                }

                if (realObject != null)
                {
                    (_realObjectsByIndex ??= new Dictionary<int, Object>())[index] = realObject;
                }
                else if (isExisting && _realObjectsByIndex != null)
                {
                    _realObjectsByIndex.Remove(index);
                    if (_realObjectsByIndex.Count == 0)
                    {
                        _realObjectsByIndex = null;
                    }
                }

                if (tag != null)
                {
                    (_tagsByIndex ??= new Dictionary<int, object>())[index] = tag;
                }
                else if (isExisting && _tagsByIndex != null)
                {
                    _tagsByIndex.Remove(index);
                    if (_tagsByIndex.Count == 0)
                    {
                        _tagsByIndex = null;
                    }
                }

                if (!isExisting)
                {
                    _count = index + 1;
                }
            }
            finally
            {
                EndMutationUnlocked();
            }

            EnqueuePendingUnlocked(index);
            return index;
        }

        private SerializedFile? GetEffectiveSourceFileUnlocked(int index, int originId)
        {
            if (_sourceFilesByIndex != null && _sourceFilesByIndex.TryGetValue(index, out SerializedFile? perIdx))
            {
                return perIdx;
            }
            if (_sourceFileByOriginId != null && _sourceFileByOriginId.TryGetValue(originId, out SerializedFile? originFile))
            {
                return originFile;
            }
            return null;
        }

        private void RemoveSourceFileOverrideUnlocked(int index)
        {
            if (_sourceFilesByIndex != null && _sourceFilesByIndex.Remove(index) && _sourceFilesByIndex.Count == 0)
            {
                _sourceFilesByIndex = null;
            }
        }

        private void ApplySourceFileToMovedIndexUnlocked(int index, int newOriginId, SerializedFile? effectiveFile)
        {
            if (_sourceFileByOriginId != null && _sourceFileByOriginId.TryGetValue(newOriginId, out SerializedFile? newOriginFile))
            {
                if (ReferenceEquals(effectiveFile, newOriginFile))
                {
                    RemoveSourceFileOverrideUnlocked(index);
                }
                else
                {
                    (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[index] = effectiveFile;
                }
                return;
            }

            if (effectiveFile != null)
            {
                if (_indicesByOriginId[newOriginId].Count == 1)
                {
                    (_sourceFileByOriginId ??= new Dictionary<int, SerializedFile>())[newOriginId] = effectiveFile;
                    RemoveSourceFileOverrideUnlocked(index);
                }
                else
                {
                    (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[index] = effectiveFile;
                }
            }
            else
            {
                RemoveSourceFileOverrideUnlocked(index);
            }
        }

        private void MoveIndexOriginUnlocked(int index, int oldOriginId, int newOriginId)
        {
            if (oldOriginId == newOriginId)
            {
                return;
            }

            BeginMutationUnlocked();
            try
            {
                SerializedFile? effectiveFile = GetEffectiveSourceFileUnlocked(index, oldOriginId);

                if (oldOriginId > 0 && oldOriginId < _indicesByOriginId.Count)
                {
                    List<int> oldList = _indicesByOriginId[oldOriginId];
                    oldList.Remove(index);
                    if (oldList.Count == 0 && _sourceFileByOriginId != null)
                    {
                        _sourceFileByOriginId.Remove(oldOriginId);
                        if (_sourceFileByOriginId.Count == 0)
                        {
                            _sourceFileByOriginId = null;
                        }
                    }
                }

                Volatile.Write(ref _originIds[index], newOriginId);
                _indicesByOriginId[newOriginId].Add(index);

                ApplySourceFileToMovedIndexUnlocked(index, newOriginId, effectiveFile);
            }
            finally
            {
                EndMutationUnlocked();
            }
        }

        private void MoveAllIndicesOriginUnlocked(int oldOriginId, int newOriginId)
        {
            if (oldOriginId == newOriginId)
            {
                return;
            }

            List<int> oldList = _indicesByOriginId[oldOriginId];
            if (oldList.Count == 0)
            {
                if (_sourceFileByOriginId != null && _sourceFileByOriginId.Remove(oldOriginId) && _sourceFileByOriginId.Count == 0)
                {
                    _sourceFileByOriginId = null;
                }
                return;
            }

            BeginMutationUnlocked();
            try
            {
                List<int> newList = _indicesByOriginId[newOriginId];
                bool newWasEmpty = newList.Count == 0;

                SerializedFile? oldOriginFile = null;
                bool hasOldOriginFile = _sourceFileByOriginId != null && _sourceFileByOriginId.Remove(oldOriginId, out oldOriginFile);
                if (_sourceFileByOriginId != null && _sourceFileByOriginId.Count == 0)
                {
                    _sourceFileByOriginId = null;
                }

                SerializedFile? newOriginFile = null;
                bool hasNewOriginFile = _sourceFileByOriginId != null && _sourceFileByOriginId.TryGetValue(newOriginId, out newOriginFile);

                if (newWasEmpty && !hasNewOriginFile && hasOldOriginFile && oldOriginFile != null)
                {
                    (_sourceFileByOriginId ??= new Dictionary<int, SerializedFile>())[newOriginId] = oldOriginFile;
                    newOriginFile = oldOriginFile;
                    hasNewOriginFile = true;
                }

                bool originFilesMatch = ReferenceEquals(oldOriginFile, newOriginFile);
                newList.EnsureCapacity(newList.Count + oldList.Count);
                for (int k = 0; k < oldList.Count; k++)
                {
                    int idx = oldList[k];
                    Volatile.Write(ref _originIds[idx], newOriginId);
                    newList.Add(idx);

                    if (!originFilesMatch)
                    {
                        SerializedFile? perIdxFile = null;
                        bool hadPerIdx = _sourceFilesByIndex != null && _sourceFilesByIndex.TryGetValue(idx, out perIdxFile);
                        SerializedFile? effectiveFile = hadPerIdx ? perIdxFile : oldOriginFile;
                        if (ReferenceEquals(effectiveFile, newOriginFile))
                        {
                            if (hadPerIdx)
                            {
                                _sourceFilesByIndex!.Remove(idx);
                            }
                        }
                        else
                        {
                            (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[idx] = effectiveFile;
                        }
                    }
                }

                oldList.Clear();
                oldList.TrimExcess();

                if (_sourceFilesByIndex != null && _sourceFilesByIndex.Count == 0)
                {
                    _sourceFilesByIndex = null;
                }
            }
            finally
            {
                EndMutationUnlocked();
            }
        }

        private void BeginMutationUnlocked(bool bumpLogicalVersion = true)
        {
            if (_seqlockDepth++ == 0)
            {
                Interlocked.Increment(ref _seqlockSequence);
                Thread.MemoryBarrier();
            }

            if (bumpLogicalVersion)
            {
                _seqlockLogicalMutationPending = true;
            }
        }

        private void EndMutationUnlocked(bool publishSnapshot = true)
        {
            if (--_seqlockDepth == 0)
            {
                if (_seqlockLogicalMutationPending)
                {
                    _seqlockLogicalMutationPending = false;
                    Interlocked.Increment(ref _mutationVersion);
                }

                Thread.MemoryBarrier();
                Interlocked.Increment(ref _seqlockSequence);
                if (publishSnapshot)
                {
                    PublishReadSnapshotUnlocked();
                }
            }
        }

        private void PublishReadSnapshotUnlocked()
        {
            if (_writeBatchDepth > 0)
            {
                _snapshotDirtyInBatch = true;
                return;
            }

            if (_originsSnapshot.Length != _origins.Count)
            {
                _originsSnapshot = _origins.ToArray();
            }

            var snapshot = new ArenaReadSnapshot(
                _count,
                _generation,
                Interlocked.Read(ref _mutationVersion),
                Interlocked.Read(ref _seqlockSequence),
                _stringPool.Count + _containerPathTable.UniqueSegmentCount,
                _containerPathTable.UniqueSegmentCount,
                _containerPathTable.UniquePathCount,
                _sourceFilesByIndex != null && _sourceFilesByIndex.Count > 0,
                _originIds,
                _pathIds,
                _byteStarts,
                _byteSizes,
                _classIds,
                _nameIds,
                _containerDirIds,
                _containerLeafIds,
                _originsSnapshot,
                _stringPool.CaptureReadSnapshot(),
                _containerPathTable.CaptureReadSnapshot());
            Volatile.Write(ref _publishedSnapshot, snapshot);
        }

        private void BuildPathIdIndexUnlocked()
        {
            int count = _count;
            if (count == 0)
            {
                _pathIdBuckets = Array.Empty<int>();
                _pathIdNext = Array.Empty<int>();
                return;
            }

            long targetBuckets = ((long)count * 4L + 2L) / 3L;
            int bucketCount = 16;
            while (bucketCount < targetBuckets && bucketCount < 0x40000000)
            {
                bucketCount <<= 1;
            }

            int[] buckets = new int[bucketCount];
            Array.Fill(buckets, -1);
            int[] next = new int[count];
            int mask = bucketCount - 1;
            long[] pathIds = new long[count];
            Array.Copy(_pathIds, pathIds, count);

            for (int i = count - 1; i >= 0; i--)
            {
                int bucket = HashPathId(pathIds[i]) & mask;
                next[i] = buckets[bucket];
                buckets[bucket] = i;
            }

            _pathIdBuckets = buckets;
            _pathIdNext = next;
            Volatile.Write(ref _publishedPathIdIndex, new PathIdIndexSnapshot(Interlocked.Read(ref _mutationVersion), count, buckets, next, pathIds));
        }

        private static int HashPathId(long pathId)
        {
            unchecked
            {
                ulong z = (ulong)pathId;
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
                z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
                z ^= z >> 31;
                return (int)(z & 0x7FFFFFFFUL);
            }
        }

        private int[] GetIndicesForClassUnlocked(ClassIDType type)
        {
            if (_count == 0)
            {
                return Array.Empty<int>();
            }

            if (_indicesByClass == null)
            {
                BuildClassIndexUnlocked();
            }

            if (_indicesByClass!.TryGetValue(type, out int[]? bucket) && bucket.Length > 0)
            {
                return (int[])bucket.Clone();
            }

            return Array.Empty<int>();
        }

        private int[] GetIndicesForClassesUnlocked(IReadOnlyCollection<ClassIDType> types)
        {
            ArgumentNullException.ThrowIfNull(types);
            if (_count == 0 || types.Count == 0)
            {
                return Array.Empty<int>();
            }

            if (_indicesByClass == null)
            {
                BuildClassIndexUnlocked();
            }

            return GetIndicesForClassesFromMap(_indicesByClass!, types);
        }

        private static int[] GetIndicesForClassesFromMap(Dictionary<ClassIDType, int[]> map, IReadOnlyCollection<ClassIDType> types)
        {
            HashSet<ClassIDType>? seen = types.Count > 1 ? new HashSet<ClassIDType>(types.Count) : null;
            int total = 0;
            int nonEmptyBuckets = 0;
            int[]? singleBucket = null;

            foreach (ClassIDType type in types)
            {
                if (seen != null && !seen.Add(type))
                {
                    continue;
                }

                if (map.TryGetValue(type, out int[]? bucket) && bucket.Length > 0)
                {
                    singleBucket = bucket;
                    total += bucket.Length;
                    nonEmptyBuckets++;
                }
            }

            if (total == 0)
            {
                return Array.Empty<int>();
            }

            if (nonEmptyBuckets == 1)
            {
                return (int[])singleBucket!.Clone();
            }

            int[] result = new int[total];
            int offset = 0;
            foreach (ClassIDType type in seen!)
            {
                if (map.TryGetValue(type, out int[]? bucket) && bucket.Length > 0)
                {
                    Array.Copy(bucket, 0, result, offset, bucket.Length);
                    offset += bucket.Length;
                }
            }

            Array.Sort(result);
            return result;
        }

        private void BuildClassIndexUnlocked()
        {
            int count = _count;
            var map = new Dictionary<ClassIDType, int[]>();
            if (count == 0)
            {
                _indicesByClass = map;
                Volatile.Write(ref _publishedClassIndex, new ClassIndexSnapshot(Interlocked.Read(ref _mutationVersion), map));
                return;
            }

            var slotByClass = new Dictionary<int, int>(32);
            var classIdsList = new List<int>(32);
            var countsList = new List<int>(32);
            int[] classIds = _classIds;

            int lastClass = 0;
            int lastSlot = -1;
            for (int i = 0; i < count; i++)
            {
                int c = classIds[i];
                int slot;
                if (c == lastClass && lastSlot >= 0)
                {
                    slot = lastSlot;
                    countsList[slot]++;
                }
                else if (slotByClass.TryGetValue(c, out slot))
                {
                    lastClass = c;
                    lastSlot = slot;
                    countsList[slot]++;
                }
                else
                {
                    slot = classIdsList.Count;
                    slotByClass[c] = slot;
                    classIdsList.Add(c);
                    countsList.Add(1);
                    lastClass = c;
                    lastSlot = slot;
                }
            }

            int numClasses = classIdsList.Count;
            int[][] buckets = new int[numClasses][];
            int[] cursors = new int[numClasses];
            for (int s = 0; s < numClasses; s++)
            {
                int[] arr = new int[countsList[s]];
                buckets[s] = arr;
                map[(ClassIDType)classIdsList[s]] = arr;
            }

            lastClass = 0;
            lastSlot = -1;
            for (int i = 0; i < count; i++)
            {
                int c = classIds[i];
                int slot = (c == lastClass && lastSlot >= 0) ? lastSlot : slotByClass[c];
                lastClass = c;
                lastSlot = slot;
                buckets[slot][cursors[slot]++] = i;
            }

            _indicesByClass = map;
            Volatile.Write(ref _publishedClassIndex, new ClassIndexSnapshot(Interlocked.Read(ref _mutationVersion), map));
        }

        private SourceOriginRecord GetOrAddOriginUnlocked(
            string serializedFileName,
            string originalPath,
            string sourceHash,
            string unityVersion,
            string uniqueIdFileName,
            string? uniqueIdPrefix)
        {
            string normFile = serializedFileName ?? string.Empty;
            string normPath = originalPath ?? string.Empty;
            string normHash = sourceHash ?? string.Empty;
            string normVer = unityVersion ?? string.Empty;
            string normUidFile = string.IsNullOrWhiteSpace(uniqueIdFileName) ? "unknown" : uniqueIdFileName;

            SourceOriginRecord last = _lastOrigin;
            if (last.OriginId > 0
                && string.Equals(last.SerializedFileName, normFile, StringComparison.Ordinal)
                && string.Equals(last.OriginalPath, normPath, StringComparison.Ordinal)
                && string.Equals(last.SourceHash, normHash, StringComparison.Ordinal)
                && string.Equals(last.UnityVersion, normVer, StringComparison.Ordinal)
                && string.Equals(last.UniqueIdFileName, normUidFile, StringComparison.Ordinal))
            {
                return last;
            }

            var tupleKey = (normFile, normPath, normHash, normVer, normUidFile);
            if (_originIdByTuple.TryGetValue(tupleKey, out int existingOriginId))
            {
                SourceOriginRecord found = _origins[existingOriginId];
                _lastOrigin = found;
                return found;
            }

            string prefix = uniqueIdPrefix ?? string.Concat(normUidFile, "#", normHash);
            int keyOriginId = GetOrAddKeyOriginIdUnlocked(prefix);
            int newOriginId = _origins.Count;

            var record = new SourceOriginRecord(
                newOriginId,
                keyOriginId,
                normFile,
                normPath,
                normHash,
                normVer,
                normUidFile,
                prefix);

            _origins.Add(record);
            _originIdByTuple[tupleKey] = newOriginId;
            _indicesByOriginId.Add(new List<int>(4));

            if (!string.IsNullOrEmpty(normFile))
            {
                AddOriginByFileNameUnlocked(normFile, newOriginId);
                string canonicalFile = NormalizeSerializedFileName(normFile);
                if (!string.IsNullOrEmpty(canonicalFile)
                    && !string.Equals(canonicalFile, normFile, StringComparison.OrdinalIgnoreCase))
                {
                    AddOriginByFileNameUnlocked(canonicalFile, newOriginId);
                }
            }

            _lastOrigin = record;
            return record;
        }

        private void AddOriginByFileNameUnlocked(string fileName, int originId)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return;
            }

            if (!_originIdsByFileName.TryGetValue(fileName, out List<int>? fileOriginIds))
            {
                fileOriginIds = new List<int>(2);
                _originIdsByFileName[fileName] = fileOriginIds;
            }

            if (!fileOriginIds.Contains(originId))
            {
                fileOriginIds.Add(originId);
            }
        }

        private bool TryGetOriginIdsForFileNameUnlocked(string? fileName, out List<int>? originIds)
        {
            originIds = null;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            if (_originIdsByFileName.TryGetValue(fileName, out originIds) && originIds.Count > 0)
            {
                return true;
            }

            string normalized = NormalizeSerializedFileName(fileName);
            if (!string.IsNullOrEmpty(normalized)
                && !string.Equals(normalized, fileName, StringComparison.OrdinalIgnoreCase)
                && _originIdsByFileName.TryGetValue(normalized, out originIds)
                && originIds.Count > 0)
            {
                return true;
            }

            originIds = null;
            return false;
        }

        private int GetOrAddKeyOriginIdUnlocked(string prefix)
        {
            if (!_keyOriginIdByPrefix.TryGetValue(prefix, out int keyOriginId))
            {
                keyOriginId = AssetHandleOrigin.GetOrAddKeyOriginId(prefix);
                _keyOriginIdByPrefix[prefix] = keyOriginId;
            }

            return keyOriginId;
        }

        private void SplitAndInternContainerUnlocked(ReadOnlySpan<char> container, out int dirId, out int leafId)
        {
            if (container.IsEmpty)
            {
                dirId = 0;
                leafId = 0;
                return;
            }

            int lastSlash = container.LastIndexOfAny('/', '\\');
            if (lastSlash < 0)
            {
                dirId = 0;
                leafId = _stringPool.GetOrAdd(container);
                return;
            }

            dirId = _containerPathTable.GetOrAddPath(container.Slice(0, lastSlash + 1));
            leafId = _stringPool.GetOrAdd(container.Slice(lastSlash + 1));
        }

        private void SplitAndInternContainerUtf8Unlocked(ReadOnlySpan<byte> utf8Container, out int dirId, out int leafId)
        {
            if (utf8Container.IsEmpty)
            {
                dirId = 0;
                leafId = 0;
                return;
            }

            int lastSlash = utf8Container.LastIndexOfAny((byte)'/', (byte)'\\');
            if (lastSlash < 0)
            {
                dirId = 0;
                leafId = _stringPool.GetOrAddUtf8(utf8Container);
                return;
            }

            dirId = _containerPathTable.GetOrAddPathUtf8(utf8Container.Slice(0, lastSlash + 1));
            leafId = _stringPool.GetOrAddUtf8(utf8Container.Slice(lastSlash + 1));
        }

        private void EnsureRowCapacityUnlocked(int required)
        {
            if (required <= _originIds.Length)
            {
                return;
            }

            int newCap = Math.Max(16, _originIds.Length);
            while (newCap < required)
            {
                newCap = newCap > Array.MaxLength / 2 ? required : newCap * 2;
            }

            Array.Resize(ref _originIds, newCap);
            Array.Resize(ref _pathIds, newCap);
            Array.Resize(ref _byteStarts, newCap);
            Array.Resize(ref _byteSizes, newCap);
            Array.Resize(ref _classIds, newCap);
            Array.Resize(ref _nameIds, newCap);
            Array.Resize(ref _containerDirIds, newCap);
            Array.Resize(ref _containerLeafIds, newCap);
            if (_containerPriorities != null)
            {
                Array.Resize(ref _containerPriorities, newCap);
            }
        }

        private void EnqueuePendingUnlocked(int index)
        {
            if (_pendingCount == _pendingQueue.Length)
            {
                int newCap = _pendingQueue.Length * 2;
                int[] next = new int[newCap];
                if (_pendingHead < _pendingTail)
                {
                    Array.Copy(_pendingQueue, _pendingHead, next, 0, _pendingCount);
                }
                else
                {
                    int firstPart = _pendingQueue.Length - _pendingHead;
                    Array.Copy(_pendingQueue, _pendingHead, next, 0, firstPart);
                    Array.Copy(_pendingQueue, 0, next, firstPart, _pendingTail);
                }

                _pendingQueue = next;
                _pendingHead = 0;
                _pendingTail = _pendingCount;
            }

            _pendingQueue[_pendingTail] = index;
            _pendingTail = (_pendingTail + 1) % _pendingQueue.Length;
            _pendingCount++;
        }

        private int DequeuePendingUnlocked()
        {
            int value = _pendingQueue[_pendingHead];
            _pendingHead = (_pendingHead + 1) % _pendingQueue.Length;
            _pendingCount--;
            return value;
        }

        private void ValidateIndexUnlocked(int index)
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index), index, $"Index must be in [0, {_count}).");
            }
        }

        /// <summary>
        /// Packed UTF-8 byte-slab string pool with open-chained hash table.
        /// Deduplicates strings via ReadOnlySpan&lt;char&gt; without retaining managed System.String objects on the GC heap.
        /// </summary>
        private sealed class Utf8StringPool
        {
            private const int MinSlabSize = 4096;
            private const int MaxSlabSize = 4 * 1024 * 1024;
            private const int DefaultClearStringCapacity = 256;
            private const int DefaultClearByteCapacity = 4096;

            private List<byte[]> _slabs;
            private int _activeSlabIndex;
            private int _activeSlabOffset;
            private int _nextSlabSize;
            private long _totalSlabAllocatedBytes;

            private int[] _slabIndices;
            private int[] _offsets;
            private int[] _lengths;
            private int[] _hashes;
            private int[] _next;
            private sealed class LexRankIndex
            {
                public readonly int StringCount;
                public readonly int[] Ranks;

                public LexRankIndex(int stringCount, int[] ranks)
                {
                    StringCount = stringCount;
                    Ranks = ranks;
                }
            }

            private readonly struct StringRankComparer : IComparer<int>
            {
                private readonly Utf8StringPool _pool;

                public StringRankComparer(Utf8StringPool pool)
                {
                    _pool = pool;
                }

                public int Compare(int a, int b) =>
                    CompareUtf8OrdinalIgnoreCase(_pool.GetValidUtf8Span(a), _pool.GetValidUtf8Span(b));
            }

            private int[] _buckets;
            private int _count;
            private LexRankIndex? _lexRankIndex;
            private StringPoolReadSnapshot? _cachedReadSnapshot;

            internal sealed class StringPoolReadSnapshot
            {
                public readonly byte[][] Slabs;
                public readonly int[] SlabIndices;
                public readonly int[] Offsets;
                public readonly int[] Lengths;
                public readonly int Count;

                internal StringPoolReadSnapshot(byte[][] slabs, int[] slabIndices, int[] offsets, int[] lengths, int count)
                {
                    Slabs = slabs;
                    SlabIndices = slabIndices;
                    Offsets = offsets;
                    Lengths = lengths;
                    Count = count;
                }

                internal ReadOnlySpan<byte> GetValidUtf8Span(int id)
                {
                    if (id <= 0 || id >= Count)
                    {
                        return ReadOnlySpan<byte>.Empty;
                    }

                    int len = Lengths[id];
                    return len <= 0
                        ? ReadOnlySpan<byte>.Empty
                        : Slabs[SlabIndices[id]].AsSpan(Offsets[id], len);
                }

                internal string GetString(int id)
                {
                    ReadOnlySpan<byte> bytes = GetValidUtf8Span(id);
                    return bytes.IsEmpty ? string.Empty : Encoding.UTF8.GetString(bytes);
                }
            }

            public StringPoolReadSnapshot CaptureReadSnapshot()
            {
                var cached = _cachedReadSnapshot;
                if (cached != null
                    && cached.Count == _count
                    && ReferenceEquals(cached.SlabIndices, _slabIndices)
                    && cached.Slabs.Length == _slabs.Count
                    && (_slabs.Count == 0 || ReferenceEquals(cached.Slabs[^1], _slabs[^1]))
                    && (_activeSlabIndex < 0 || _activeSlabIndex >= _slabs.Count || ReferenceEquals(cached.Slabs[_activeSlabIndex], _slabs[_activeSlabIndex])))
                {
                    return cached;
                }

                var snapshot = new StringPoolReadSnapshot(_slabs.ToArray(), _slabIndices, _offsets, _lengths, _count);
                _cachedReadSnapshot = snapshot;
                return snapshot;
            }

            public int Count => _count;

            public Utf8StringPool(int initialStringCapacity, int initialByteCapacity)
            {
                int strCap = NextPowerOfTwo(Math.Max(64, initialStringCapacity));
                int initialSlabBytes = Math.Clamp(initialByteCapacity, MinSlabSize, MaxSlabSize);
                _slabs = new List<byte[]>(8) { new byte[initialSlabBytes] };
                _activeSlabIndex = 0;
                _activeSlabOffset = 0;
                _totalSlabAllocatedBytes = initialSlabBytes;
                _nextSlabSize = initialSlabBytes < MaxSlabSize
                    ? Math.Min(MaxSlabSize, initialSlabBytes * 4)
                    : MaxSlabSize;

                _slabIndices = new int[strCap];
                _offsets = new int[strCap];
                _lengths = new int[strCap];
                _hashes = new int[strCap];
                _next = new int[strCap];
                _buckets = new int[strCap];
                Array.Fill(_buckets, -1);

                _slabIndices[0] = 0;
                _offsets[0] = 0;
                _lengths[0] = 0;
                _hashes[0] = 0;
                _next[0] = -1;
                _count = 1;
                Volatile.Write(ref _lexRankIndex, null);
            }

            public int GetOrAdd(ReadOnlySpan<char> chars)
            {
                if (chars.IsEmpty)
                {
                    return 0;
                }

                int maxByteCount = Encoding.UTF8.GetMaxByteCount(chars.Length);
                byte[]? rented = null;
                Span<byte> utf8Buf = maxByteCount <= 512
                    ? stackalloc byte[512]
                    : (rented = ArrayPool<byte>.Shared.Rent(maxByteCount));

                try
                {
                    int byteLen = Encoding.UTF8.GetBytes(chars, utf8Buf);
                    return GetOrAddUtf8(utf8Buf[..byteLen]);
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }

            public int GetOrAddUtf8(ReadOnlySpan<byte> utf8Span)
            {
                int byteLen = utf8Span.Length;
                if (byteLen == 0)
                {
                    return 0;
                }

                int hash = ComputeUtf8Hash(utf8Span);
                int bucketMask = _buckets.Length - 1;
                int bucket = hash & bucketMask;

                for (int id = _buckets[bucket]; id != -1; id = _next[id])
                {
                    if (_hashes[id] == hash
                        && _lengths[id] == byteLen
                        && _slabs[_slabIndices[id]].AsSpan(_offsets[id], byteLen).SequenceEqual(utf8Span))
                    {
                        return id;
                    }
                }

                if (_count + 1 > ((long)_buckets.Length * 3) >> 2 && _buckets.Length <= 0x20000000)
                {
                    Rehash(_buckets.Length * 2);
                    bucket = hash & (_buckets.Length - 1);
                }

                int newId = _count++;
                EnsureStringCapacity(newId + 1);
                AppendBytes(utf8Span, out int slabIndex, out int slabOffset);

                _slabIndices[newId] = slabIndex;
                _offsets[newId] = slabOffset;
                _lengths[newId] = byteLen;
                _hashes[newId] = hash;

                _next[newId] = _buckets[bucket];
                _buckets[bucket] = newId;
                Volatile.Write(ref _lexRankIndex, null);
                return newId;
            }

            private void AppendBytes(ReadOnlySpan<byte> utf8Span, out int slabIndex, out int slabOffset)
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

                if (byteLen > MaxSlabSize)
                {
                    byte[] dedicated = new byte[byteLen];
                    utf8Span.CopyTo(dedicated);
                    slabIndex = _slabs.Count;
                    _slabs.Add(dedicated);
                    _totalSlabAllocatedBytes += byteLen;
                    slabOffset = 0;
                    return;
                }

                int slabSize = Math.Max(_nextSlabSize, NextPowerOfTwo(byteLen));
                if (slabSize > MaxSlabSize)
                {
                    slabSize = MaxSlabSize;
                }

                byte[] nextSlab = new byte[slabSize];
                utf8Span.CopyTo(nextSlab);
                slabIndex = _slabs.Count;
                _slabs.Add(nextSlab);
                _totalSlabAllocatedBytes += slabSize;
                _activeSlabIndex = slabIndex;
                _activeSlabOffset = byteLen;
                slabOffset = 0;

                if (_nextSlabSize < MaxSlabSize)
                {
                    _nextSlabSize = Math.Min(MaxSlabSize, _nextSlabSize * 4);
                }
            }

            public string GetString(int id)
            {
                ReadOnlySpan<byte> bytes = GetValidUtf8Span(id);
                return bytes.IsEmpty ? string.Empty : Encoding.UTF8.GetString(bytes);
            }

            public int GetUtf8Length(int id)
            {
                if (id <= 0 || id >= _count)
                {
                    return 0;
                }

                return _lengths[id];
            }

            public bool StartsWithAsciiOrdinal(int id, ReadOnlySpan<byte> asciiPrefix)
            {
                ReadOnlySpan<byte> bytes = GetValidUtf8Span(id);
                if (bytes.Length < asciiPrefix.Length)
                {
                    return false;
                }

                return bytes.Slice(0, asciiPrefix.Length).SequenceEqual(asciiPrefix);
            }

            public bool ContainsOrdinalIgnoreCase(
                int id,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii = true)
            {
                if (id <= 0 || id >= _count || charNeedle.IsEmpty)
                {
                    return false;
                }

                ReadOnlySpan<byte> bytes = GetValidUtf8Span(id);
                if (bytes.Length < charNeedle.Length)
                {
                    return false;
                }

                if (Ascii.IsValid(bytes))
                {
                    if (isAsciiNeedle)
                    {
                        return ContainsAsciiIgnoreCase(bytes, upperAsciiNeedle);
                    }

                    if (!canMatchPureAscii)
                    {
                        return false;
                    }
                }

                return ContainsUtf16Fallback(bytes, ReadOnlySpan<byte>.Empty, charNeedle);
            }

            public bool ContainsTwoPartOrdinalIgnoreCase(
                int prefixId,
                int leafId,
                ReadOnlySpan<byte> upperAsciiNeedle,
                ReadOnlySpan<char> charNeedle,
                bool isAsciiNeedle,
                bool canMatchPureAscii = true)
            {
                if (charNeedle.IsEmpty)
                {
                    return false;
                }

                ReadOnlySpan<byte> prefixBytes = GetValidUtf8Span(prefixId);
                ReadOnlySpan<byte> leafBytes = GetValidUtf8Span(leafId);
                if (prefixBytes.IsEmpty)
                {
                    if (leafBytes.Length < charNeedle.Length)
                    {
                        return false;
                    }

                    if (Ascii.IsValid(leafBytes))
                    {
                        if (isAsciiNeedle)
                        {
                            return ContainsAsciiIgnoreCase(leafBytes, upperAsciiNeedle);
                        }

                        if (!canMatchPureAscii)
                        {
                            return false;
                        }
                    }

                    return ContainsUtf16Fallback(leafBytes, ReadOnlySpan<byte>.Empty, charNeedle);
                }

                if (leafBytes.IsEmpty)
                {
                    if (prefixBytes.Length < charNeedle.Length)
                    {
                        return false;
                    }

                    if (Ascii.IsValid(prefixBytes))
                    {
                        if (isAsciiNeedle)
                        {
                            return ContainsAsciiIgnoreCase(prefixBytes, upperAsciiNeedle);
                        }

                        if (!canMatchPureAscii)
                        {
                            return false;
                        }
                    }

                    return ContainsUtf16Fallback(prefixBytes, ReadOnlySpan<byte>.Empty, charNeedle);
                }

                int totalLen = prefixBytes.Length + leafBytes.Length;
                if (totalLen < charNeedle.Length)
                {
                    return false;
                }

                bool bothAscii = Ascii.IsValid(prefixBytes) && Ascii.IsValid(leafBytes);
                if (!isAsciiNeedle && !canMatchPureAscii && bothAscii)
                {
                    return false;
                }

                if (isAsciiNeedle && bothAscii)
                {
                    int needleLen = upperAsciiNeedle.Length;
                    if (prefixBytes.Length >= needleLen && ContainsAsciiIgnoreCase(prefixBytes, upperAsciiNeedle))
                    {
                        return true;
                    }

                    if (leafBytes.Length >= needleLen && ContainsAsciiIgnoreCase(leafBytes, upperAsciiNeedle))
                    {
                        return true;
                    }

                    int startMin = Math.Max(0, prefixBytes.Length - needleLen + 1);
                    int startMax = Math.Min(prefixBytes.Length - 1, totalLen - needleLen);
                    for (int start = startMin; start <= startMax; start++)
                    {
                        bool matched = true;
                        for (int j = 0; j < needleLen; j++)
                        {
                            int pos = start + j;
                            byte b = pos < prefixBytes.Length ? prefixBytes[pos] : leafBytes[pos - prefixBytes.Length];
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

                return ContainsUtf16Fallback(prefixBytes, leafBytes, charNeedle);
            }

            public bool ContainerContainsFbxSegment(int prefixId, int leafId)
            {
                if (leafId > 0 && leafId < _count)
                {
                    ReadOnlySpan<byte> leafBytes = GetValidUtf8Span(leafId);
                    if (!leafBytes.IsEmpty && AnySegmentEndsWithFbx(leafBytes))
                    {
                        return true;
                    }
                }

                if (prefixId > 0 && prefixId < _count)
                {
                    ReadOnlySpan<byte> prefixBytes = GetValidUtf8Span(prefixId);
                    if (!prefixBytes.IsEmpty && AnySegmentEndsWithFbx(prefixBytes))
                    {
                        return true;
                    }
                }

                return false;
            }

            public int[] GetLexRanksSnapshot()
            {
                return (int[])GetOrBuildLexRankIndex().Ranks.Clone();
            }

            public int[] GetLeafLexRanksSnapshot()
            {
                int[] clone = (int[])GetOrBuildLexRankIndex().Ranks.Clone();
                if (clone.Length > 0)
                {
                    clone[0] = -1;
                }

                return clone;
            }

            private LexRankIndex GetOrBuildLexRankIndex()
            {
                LexRankIndex? existing = Volatile.Read(ref _lexRankIndex);
                if (existing != null && existing.StringCount == _count)
                {
                    return existing;
                }

                LexRankIndex built = BuildLexRankIndex();
                Volatile.Write(ref _lexRankIndex, built);
                return built;
            }

            private LexRankIndex BuildLexRankIndex()
            {
                int count = _count;
                if (count <= 1)
                {
                    return new LexRankIndex(count, new int[count]);
                }

                int nonEmptyCount = count - 1;
                int[] order = ArrayPool<int>.Shared.Rent(nonEmptyCount);
                try
                {
                    for (int id = 1; id < count; id++)
                    {
                        order[id - 1] = id;
                    }

                    order.AsSpan(0, nonEmptyCount).Sort(new StringRankComparer(this));

                    int[] ranks = new int[count];
                    int prevId = order[0];
                    ranks[prevId] = 0;
                    int distinctRanks = 1;

                    for (int k = 1; k < nonEmptyCount; k++)
                    {
                        int curId = order[k];
                        if (CompareUtf8OrdinalIgnoreCase(GetValidUtf8Span(prevId), GetValidUtf8Span(curId)) == 0)
                        {
                            ranks[curId] = distinctRanks - 1;
                        }
                        else
                        {
                            ranks[curId] = distinctRanks++;
                            prevId = curId;
                        }
                    }

                    // Empty string (ID 0) sorts strictly after all non-empty entries.
                    ranks[0] = distinctRanks;
                    return new LexRankIndex(count, ranks);
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(order);
                }
            }

            public int CompareOrdinalIgnoreCase(int leftId, int rightId)
            {
                if (leftId == rightId)
                {
                    return 0;
                }

                LexRankIndex? lex = Volatile.Read(ref _lexRankIndex);
                if (lex != null && lex.StringCount == _count && (uint)leftId < (uint)lex.StringCount && (uint)rightId < (uint)lex.StringCount)
                {
                    return lex.Ranks[leftId].CompareTo(lex.Ranks[rightId]);
                }

                ReadOnlySpan<byte> left = GetValidUtf8Span(leftId);
                ReadOnlySpan<byte> right = GetValidUtf8Span(rightId);
                bool leftEmpty = left.IsEmpty;
                bool rightEmpty = right.IsEmpty;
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

                return CompareUtf8OrdinalIgnoreCase(left, right);
            }

            public int CompareTwoPartOrdinalIgnoreCase(int leftDirId, int leftLeafId, int rightDirId, int rightLeafId)
            {
                if (leftDirId == rightDirId && leftLeafId == rightLeafId)
                {
                    return 0;
                }

                ReadOnlySpan<byte> leftDir = GetValidUtf8Span(leftDirId);
                ReadOnlySpan<byte> leftLeaf = GetValidUtf8Span(leftLeafId);
                ReadOnlySpan<byte> rightDir = GetValidUtf8Span(rightDirId);
                ReadOnlySpan<byte> rightLeaf = GetValidUtf8Span(rightLeafId);

                bool leftEmpty = leftDir.IsEmpty && leftLeaf.IsEmpty;
                bool rightEmpty = rightDir.IsEmpty && rightLeaf.IsEmpty;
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

                if (leftDirId == rightDirId)
                {
                    return CompareUtf8OrdinalIgnoreCase(leftLeaf, rightLeaf);
                }

                return CompareUtf8TwoPartOrdinalIgnoreCase(leftDir, leftLeaf, rightDir, rightLeaf);
            }

            public ReadOnlySpan<byte> GetValidUtf8Span(int id)
            {
                if (id <= 0 || id >= _count)
                {
                    return ReadOnlySpan<byte>.Empty;
                }

                int len = _lengths[id];
                return len <= 0 ? ReadOnlySpan<byte>.Empty : _slabs[_slabIndices[id]].AsSpan(_offsets[id], len);
            }

            public static bool IsAscii(ReadOnlySpan<byte> bytes) =>
                Ascii.IsValid(bytes);

            public static bool ContainsAsciiIgnoreCaseMixedNeedle(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
            {
                int needleLen = needle.Length;
                int limit = haystack.Length - needleLen;
                if (limit < 0)
                {
                    return false;
                }

                byte firstUpper = ToUpperAscii(needle[0]);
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
                        if (ToUpperAscii(haystack[pos + j]) != ToUpperAscii(needle[j]))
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

            public static bool ContainsUtf8Fallback(ReadOnlySpan<byte> haystackUtf8, ReadOnlySpan<byte> needleUtf8)
            {
                char[]? rentedNeedle = null;
                Span<char> needleBuf = needleUtf8.Length <= 256
                    ? stackalloc char[256]
                    : (rentedNeedle = ArrayPool<char>.Shared.Rent(needleUtf8.Length));
                try
                {
                    int needleWritten = Encoding.UTF8.GetChars(needleUtf8, needleBuf);
                    return ContainsUtf16Fallback(haystackUtf8, ReadOnlySpan<byte>.Empty, needleBuf.Slice(0, needleWritten));
                }
                finally
                {
                    if (rentedNeedle != null)
                    {
                        ArrayPool<char>.Shared.Return(rentedNeedle);
                    }
                }
            }

            private static byte ToUpperAscii(byte b) =>
                (uint)(b - 'a') <= ('z' - 'a') ? (byte)(b - 32) : b;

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
                    ReadOnlySpan<byte> searchWindow = haystack.Slice(i, limit - i + 1);
                    int rel = firstUpper == firstLower
                        ? searchWindow.IndexOf(firstUpper)
                        : searchWindow.IndexOfAny(firstUpper, firstLower);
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

            private static bool AnySegmentEndsWithFbx(ReadOnlySpan<byte> bytes)
            {
                ReadOnlySpan<byte> remaining = bytes;
                while (!remaining.IsEmpty)
                {
                    int sep = remaining.IndexOfAny((byte)'/', (byte)'\\');
                    ReadOnlySpan<byte> segment;
                    if (sep < 0)
                    {
                        segment = remaining;
                        remaining = default;
                    }
                    else
                    {
                        segment = remaining.Slice(0, sep);
                        remaining = remaining.Slice(sep + 1);
                    }

                    if (segment.Length >= 4
                        && segment[segment.Length - 4] == (byte)'.'
                        && ToUpperAscii(segment[segment.Length - 3]) == (byte)'F'
                        && ToUpperAscii(segment[segment.Length - 2]) == (byte)'B'
                        && ToUpperAscii(segment[segment.Length - 1]) == (byte)'X')
                    {
                        return true;
                    }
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
                try
                {
                    Span<char> leftBuf = leftMax <= leftStack.Length
                        ? leftStack
                        : (rentedLeft = ArrayPool<char>.Shared.Rent(leftMax));
                    Span<char> rightBuf = rightMax <= rightStack.Length
                        ? rightStack
                        : (rentedRight = ArrayPool<char>.Shared.Rent(rightMax));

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

            public bool StartsWithTrimmedAsciiIgnoreCase(int id, ReadOnlySpan<byte> asciiPrefix)
            {
                ReadOnlySpan<byte> bytes = GetValidUtf8Span(id);
                if (bytes.Length < asciiPrefix.Length)
                {
                    return false;
                }

                int start = 0;
                while (start < bytes.Length && bytes[start] <= 0x20)
                {
                    start++;
                }

                if (bytes.Length - start < asciiPrefix.Length)
                {
                    return false;
                }

                for (int i = 0; i < asciiPrefix.Length; i++)
                {
                    byte b = bytes[start + i];
                    byte p = asciiPrefix[i];
                    if (b == p)
                    {
                        continue;
                    }
                    if ((b | 0x20) == (p | 0x20) && (uint)((b | 0x20) - 'a') <= ('z' - 'a'))
                    {
                        continue;
                    }
                    return false;
                }

                return true;
            }

            public bool EndsWithAsciiIgnoreCase(int id, ReadOnlySpan<byte> asciiSuffix)
            {
                ReadOnlySpan<byte> bytes = GetValidUtf8Span(id);
                int len = bytes.Length;
                if (len < asciiSuffix.Length)
                {
                    return false;
                }

                ReadOnlySpan<byte> tail = bytes.Slice(len - asciiSuffix.Length, asciiSuffix.Length);
                for (int i = 0; i < asciiSuffix.Length; i++)
                {
                    byte b = tail[i];
                    byte s = asciiSuffix[i];
                    if (b == s)
                    {
                        continue;
                    }
                    if ((b | 0x20) == (s | 0x20) && (uint)((b | 0x20) - 'a') <= ('z' - 'a'))
                    {
                        continue;
                    }
                    return false;
                }

                return true;
            }

            public bool IsCandidatePresetName(int id)
            {
                ReadOnlySpan<byte> bytes = GetValidUtf8Span(id);
                int len = bytes.Length;
                if (len < 7)
                {
                    return false;
                }

                if (bytes.IndexOf((byte)'_') < 0)
                {
                    return false;
                }

                // Reject "Unnamed_" prefix without allocating.
                ReadOnlySpan<byte> unnamed = "Unnamed_"u8;
                if (len >= unnamed.Length)
                {
                    bool matchesUnnamed = true;
                    for (int i = 0; i < unnamed.Length; i++)
                    {
                        byte b = bytes[i];
                        byte p = unnamed[i];
                        if (b != p && !((b | 0x20) == (p | 0x20) && (uint)((b | 0x20) - 'a') <= ('z' - 'a')))
                        {
                            matchesUnnamed = false;
                            break;
                        }
                    }

                    if (matchesUnnamed)
                    {
                        return false;
                    }
                }

                return true;
            }

            public string GetConcatenatedString(int prefixId, int leafId)
            {
                if (prefixId <= 0)
                {
                    return GetString(leafId);
                }

                if (leafId <= 0)
                {
                    return GetString(prefixId);
                }

                ReadOnlySpan<byte> prefixBytes = GetValidUtf8Span(prefixId);
                ReadOnlySpan<byte> leafBytes = GetValidUtf8Span(leafId);

                int maxChars = prefixBytes.Length + leafBytes.Length;
                char[]? rented = null;
                Span<char> charBuf = maxChars <= 512
                    ? stackalloc char[512]
                    : (rented = ArrayPool<char>.Shared.Rent(maxChars));

                try
                {
                    int writtenPrefix = Encoding.UTF8.GetChars(prefixBytes, charBuf);
                    int writtenLeaf = Encoding.UTF8.GetChars(leafBytes, charBuf.Slice(writtenPrefix));
                    return new string(charBuf.Slice(0, writtenPrefix + writtenLeaf));
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<char>.Shared.Return(rented);
                    }
                }
            }

            public void Clear()
            {
                int strCap = NextPowerOfTwo(DefaultClearStringCapacity);
                _slabs = new List<byte[]>(8) { new byte[DefaultClearByteCapacity] };
                _activeSlabIndex = 0;
                _activeSlabOffset = 0;
                _totalSlabAllocatedBytes = DefaultClearByteCapacity;
                _nextSlabSize = DefaultClearByteCapacity * 4;

                _slabIndices = new int[strCap];
                _offsets = new int[strCap];
                _lengths = new int[strCap];
                _hashes = new int[strCap];
                _next = new int[strCap];
                _buckets = new int[strCap];
                Array.Fill(_buckets, -1);

                _slabIndices[0] = 0;
                _offsets[0] = 0;
                _lengths[0] = 0;
                _hashes[0] = 0;
                _next[0] = -1;
                _count = 1;
                Volatile.Write(ref _lexRankIndex, null);
                _cachedReadSnapshot = null;
            }

            public void TrimExcess()
            {
                if (_activeSlabIndex >= 0 && _activeSlabIndex < _slabs.Count)
                {
                    byte[] active = _slabs[_activeSlabIndex];
                    int slack = active.Length - _activeSlabOffset;
                    if (slack >= 65_536 && _activeSlabOffset > 0)
                    {
                        int trimmedLen = Math.Max(MinSlabSize, _activeSlabOffset);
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
                if (_offsets.Length > _count && (_offsets.Length - _count) > Math.Max(1024, _count / 4))
                {
                    int target = Math.Max(1, _count);
                    Array.Resize(ref _slabIndices, target);
                    Array.Resize(ref _offsets, target);
                    Array.Resize(ref _lengths, target);
                    Array.Resize(ref _hashes, target);
                    Array.Resize(ref _next, target);
                }
            }

            public long EstimateMemoryBytes()
            {
                long total = _totalSlabAllocatedBytes;
                total += (long)_slabs.Capacity * IntPtr.Size;
                total += (long)_slabIndices.Length * sizeof(int);
                total += (long)_offsets.Length * sizeof(int);
                total += (long)_lengths.Length * sizeof(int);
                total += (long)_hashes.Length * sizeof(int);
                total += (long)_next.Length * sizeof(int);
                total += (long)_buckets.Length * sizeof(int);
                LexRankIndex? lex = Volatile.Read(ref _lexRankIndex);
                if (lex != null)
                {
                    total += 24L + (long)lex.Ranks.Length * sizeof(int);
                }
                return total;
            }

            private void EnsureStringCapacity(int required)
            {
                if (required <= _offsets.Length)
                {
                    return;
                }

                int newCap = Math.Max(1, _offsets.Length);
                while (newCap < required)
                {
                    newCap = newCap > Array.MaxLength / 2 ? required : newCap * 2;
                }

                Array.Resize(ref _slabIndices, newCap);
                Array.Resize(ref _offsets, newCap);
                Array.Resize(ref _lengths, newCap);
                Array.Resize(ref _hashes, newCap);
                Array.Resize(ref _next, newCap);
            }

            private void Rehash(int newBucketCount)
            {
                int[] newBuckets = new int[newBucketCount];
                Array.Fill(newBuckets, -1);
                int mask = newBucketCount - 1;

                for (int id = 1; id < _count; id++)
                {
                    int bucket = _hashes[id] & mask;
                    _next[id] = newBuckets[bucket];
                    newBuckets[bucket] = id;
                }

                _buckets = newBuckets;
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
                while (p < value)
                {
                    p <<= 1;
                }
                return p;
            }
        }
    }
}
