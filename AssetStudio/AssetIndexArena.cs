#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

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
        private byte[] _containerPriorities;
        private int _count;
        private int _generation;

        // Interned origin tables
        private readonly List<SourceOriginRecord> _origins;
        private readonly Dictionary<string, int> _keyOriginIdByPrefix;
        private readonly Dictionary<(string SerializedFileName, string OriginalPath, string SourceHash, string UnityVersion, string UniqueIdFileName), int> _originIdByTuple;
        private SourceOriginRecord _lastOrigin = SourceOriginRecord.Empty;

        // Packed UTF-8 string pool (stores directory prefixes, container leaves, and asset names without keeping System.String objects alive)
        private readonly Utf8StringPool _stringPool;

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
            _containerPriorities = new byte[cap];

            _origins = new List<SourceOriginRecord>(32) { SourceOriginRecord.Empty };
            _keyOriginIdByPrefix = new Dictionary<string, int>(32, StringComparer.Ordinal);
            _originIdByTuple = new Dictionary<(string, string, string, string, string), int>(32);

            _stringPool = new Utf8StringPool(initialStringCapacity: Math.Max(64, cap), initialByteCapacity: Math.Max(1024, cap * 24));
            _indexByKey = new Dictionary<AssetHandleKey, int>(cap);
            _indicesByOriginId = new List<List<int>>(32) { new List<int>(0) };
            _originIdsByFileName = new Dictionary<string, List<int>>(32, StringComparer.OrdinalIgnoreCase);

            _pendingQueue = new int[cap];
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

        public int Count
        {
            get
            {
                lock (_syncRoot)
                {
                    return _count;
                }
            }
        }

        public int OriginCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _origins.Count - 1;
                }
            }
        }

        public int InternedStringCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _stringPool.Count;
                }
            }
        }

        internal int Generation
        {
            get
            {
                lock (_syncRoot)
                {
                    return _generation;
                }
            }
        }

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
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return (ClassIDType)_classIds[index];
            }
        }

        public long GetPathId(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _pathIds[index];
            }
        }

        public long GetByteStart(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _byteStarts[index];
            }
        }

        public long GetByteSize(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _byteSizes[index];
            }
        }

        public string GetName(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _stringPool.GetString(_nameIds[index]);
            }
        }

        public string GetContainer(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _stringPool.GetConcatenatedString(_containerDirIds[index], _containerLeafIds[index]);
            }
        }

        public string GetSerializedFileName(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _origins[_originIds[index]].SerializedFileName;
            }
        }

        public string GetOriginalPath(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _origins[_originIds[index]].OriginalPath;
            }
        }

        public string GetSourceHash(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _origins[_originIds[index]].SourceHash;
            }
        }

        public string GetUnityVersion(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return _origins[_originIds[index]].UnityVersion;
            }
        }

        public SourceOriginRecord GetOrigin(int index)
        {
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

        public AssetHandle MaterializeHandle(int index)
        {
            lock (_syncRoot)
            {
                ValidateIndexUnlocked(index);
                return new AssetHandle(this, index, _generation);
            }
        }

        internal bool TryGetTypeAndOrigin(int index, int generation, out ClassIDType type, out SourceOriginRecord origin)
        {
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
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count)
                {
                    handle = null;
                    return false;
                }

                handle = new AssetHandle(this, index, _generation);
                return true;
            }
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
                _containerPriorities = new byte[DefaultInitialCapacity];

                _origins.Clear();
                _origins.TrimExcess();
                _origins.Add(SourceOriginRecord.Empty);
                _keyOriginIdByPrefix.Clear();
                _keyOriginIdByPrefix.TrimExcess();
                _originIdByTuple.Clear();
                _originIdByTuple.TrimExcess();
                _lastOrigin = SourceOriginRecord.Empty;

                _stringPool.Clear();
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
                bytes += _containerPriorities.Length;

                bytes += _stringPool.EstimateMemoryBytes();
                bytes += (long)_indexByKey.Count * 24;
                bytes += (long)_pendingQueue.Length * sizeof(int);

                for (int i = 0; i < _indicesByOriginId.Count; i++)
                {
                    bytes += (long)_indicesByOriginId[i].Capacity * sizeof(int);
                }

                for (int i = 1; i < _origins.Count; i++)
                {
                    SourceOriginRecord o = _origins[i];
                    bytes += 64 + (o.SerializedFileName.Length + o.OriginalPath.Length + o.SourceHash.Length + o.UniqueIdPrefix.Length) * sizeof(char);
                }

                return bytes;
            }
        }

        // Internal write-through mutators called by Arena-bound AssetHandle instances

        internal void SetName(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                _nameIds[index] = _stringPool.GetOrAdd((value ?? string.Empty).AsSpan());
            }
        }

        internal void SetContainer(int index, string? value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                SplitAndInternContainerUnlocked((value ?? string.Empty).AsSpan(), out int dirId, out int leafId);
                _containerDirIds[index] = dirId;
                _containerLeafIds[index] = leafId;
                _containerPriorities[index] = 0;
            }
        }

        internal void SetType(int index, ClassIDType value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                _classIds[index] = (int)value;
            }
        }

        internal void SetPathId(int index, long value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                long oldPathId = _pathIds[index];
                if (oldPathId == value) return;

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

                _pathIds[index] = value;
            }
        }

        internal void SetByteStart(int index, long value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                _byteStarts[index] = value;
            }
        }

        internal void SetByteSize(int index, long value)
        {
            lock (_syncRoot)
            {
                if ((uint)index >= (uint)_count) return;
                _byteSizes[index] = value;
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
                    if (_sourceFilesByIndex != null)
                    {
                        _sourceFilesByIndex.Remove(index);
                        if (_sourceFilesByIndex.Count == 0)
                        {
                            _sourceFilesByIndex = null;
                        }
                    }
                    return;
                }

                if (value != null || hasOriginFile)
                {
                    (_sourceFilesByIndex ??= new Dictionary<int, SerializedFile?>())[index] = value;
                }
                else if (_sourceFilesByIndex != null)
                {
                    _sourceFilesByIndex.Remove(index);
                    if (_sourceFilesByIndex.Count == 0)
                    {
                        _sourceFilesByIndex = null;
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
                publish();
        }

        internal void ReserveSourceRows(int count)
        {
            lock (_syncRoot)
            {
                // A source may overlap a cached prefix. Reserve for its rows alone, not count + _count.
                if (count > _originIds.Length)
                {
                    EnsureRowCapacityUnlocked(count);
                    _indexByKey.EnsureCapacity(count);
                }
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
                if (!_indexByKey.TryGetValue(key, out var index))
                {
                    return false;
                }

                var priority = _containerPriorities[index];
                if (!container.IsPreferredTo(priority, priority == container.Priority
                    ? _stringPool.GetConcatenatedString(_containerDirIds[index], _containerLeafIds[index])
                    : null))
                {
                    return true;
                }

                SplitAndInternContainerUnlocked(container.Path.AsSpan(), out int dirId, out int leafId);
                _containerDirIds[index] = dirId;
                _containerLeafIds[index] = leafId;
                _containerPriorities[index] = container.Priority;

                if ((ClassIDType)_classIds[index] == ClassIDType.Material)
                {
                    string currentName = _stringPool.GetString(_nameIds[index]);
                    if (string.IsNullOrEmpty(currentName)
                        || currentName.StartsWith("Unnamed_Material_", StringComparison.Ordinal))
                    {
                        ReadOnlySpan<char> matName = System.IO.Path.GetFileNameWithoutExtension(container.Path.AsSpan());
                        if (!matName.IsEmpty)
                        {
                            _nameIds[index] = _stringPool.GetOrAdd(matName);
                        }
                    }
                }

                return true;
            }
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

        internal bool TryGetIndexByFileNameAndPathId(string? fileName, long pathId, out int index)
        {
            index = -1;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            lock (_syncRoot)
            {
                if (_originIdsByFileName.TryGetValue(fileName, out List<int>? originIds) && originIds.Count > 0)
                {
                    for (int i = 0; i < originIds.Count; i++)
                    {
                        SourceOriginRecord origin = _origins[originIds[i]];
                        if (_indexByKey.TryGetValue(new AssetHandleKey(origin.KeyOriginId, pathId), out index))
                        {
                            return true;
                        }
                    }
                }

                string normalized = NormalizeSerializedFileName(fileName);
                if (!string.IsNullOrEmpty(normalized)
                    && !string.Equals(normalized, fileName, StringComparison.OrdinalIgnoreCase)
                    && _originIdsByFileName.TryGetValue(normalized, out List<int>? normalizedOriginIds)
                    && normalizedOriginIds.Count > 0)
                {
                    for (int i = 0; i < normalizedOriginIds.Count; i++)
                    {
                        SourceOriginRecord origin = _origins[normalizedOriginIds[i]];
                        if (_indexByKey.TryGetValue(new AssetHandleKey(origin.KeyOriginId, pathId), out index))
                        {
                            return true;
                        }
                    }
                }

                return false;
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
                        (_sourceFileByOriginId ??= new Dictionary<int, SerializedFile>())[effectiveOriginId] = assetsFile;
                        if (_sourceFilesByIndex != null && _sourceFilesByIndex.Count > 0)
                        {
                            for (int i = 0; i < indices.Count; i++)
                            {
                                _sourceFilesByIndex.Remove(indices[i]);
                            }
                            if (_sourceFilesByIndex.Count == 0)
                            {
                                _sourceFilesByIndex = null;
                            }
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
                                matchedSource = true;
                            }
                            else if (originDetached && sf == null)
                            {
                                // Explicit null override is now redundant after removing the origin binding,
                                // but this index did not belong to assetsFile so do not clear its RealObject/tag.
                                _sourceFilesByIndex.Remove(index);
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
            Action<string, string, string>? onUnityContainer = null)
        {
            List<ArenaOriginSceneStats> stats;
            List<(string SerializedFileName, string Name)>? candidateMonoBehaviours = null;
            List<(string Container, string SerializedFileName, string OriginalPath)>? unityContainers = null;

            lock (_syncRoot)
            {
                int originTotal = _origins.Count;
                stats = new List<ArenaOriginSceneStats>(Math.Max(0, originTotal - 1));
                Dictionary<int, int>? goScoreByNameId = scoreGameObjectName != null ? new Dictionary<int, int>() : null;
                Dictionary<string, HashSet<int>>? seenMbNameIdsBySfName = onCandidateMonoBehaviour != null
                    ? new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
                    : null;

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
                    if (seenMbNameIdsBySfName != null && !string.IsNullOrWhiteSpace(sfName))
                    {
                        if (!seenMbNameIdsBySfName.TryGetValue(sfName, out seenMbNameIds))
                        {
                            seenMbNameIds = new HashSet<int>();
                            seenMbNameIdsBySfName[sfName] = seenMbNameIds;
                        }
                    }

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
                                if (seenMbNameIds != null)
                                {
                                    int nameId = _nameIds[idx];
                                    if (nameId > 0
                                        && _stringPool.IsCandidatePresetName(nameId)
                                        && seenMbNameIds.Add(nameId))
                                    {
                                        (candidateMonoBehaviours ??= new List<(string, string)>())
                                            .Add((sfName, _stringPool.GetString(nameId)));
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
                                string container = _stringPool.GetConcatenatedString(_containerDirIds[idx], leafId);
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
                    onCandidateMonoBehaviour(item.SerializedFileName, item.Name);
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
                return UpsertRecordUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    _stringPool.GetOrAdd(name),
                    container,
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
                return UpsertRecordUnlocked(
                    key,
                    origin,
                    pathId,
                    byteStart,
                    byteSize,
                    type,
                    _stringPool.GetOrAdd(name),
                    container,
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
                index = _count++;
                EnsureRowCapacityUnlocked(_count);
                _indexByKey[key] = index;
                _originIds[index] = origin.OriginId;
                _indicesByOriginId[origin.OriginId].Add(index);
            }

            _pathIds[index] = pathId;
            _byteStarts[index] = byteStart;
            _byteSizes[index] = byteSize;
            _classIds[index] = (int)type;
            _nameIds[index] = nameId;
            _containerDirIds[index] = dirId;
            _containerLeafIds[index] = leafId;
            _containerPriorities[index] = 0;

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

            _originIds[index] = newOriginId;
            _indicesByOriginId[newOriginId].Add(index);

            ApplySourceFileToMovedIndexUnlocked(index, newOriginId, effectiveFile);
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
                _originIds[idx] = newOriginId;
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
            _indicesByOriginId.Add(new List<int>(64));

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

            dirId = _stringPool.GetOrAdd(container.Slice(0, lastSlash + 1));
            leafId = _stringPool.GetOrAdd(container.Slice(lastSlash + 1));
        }

        private void EnsureRowCapacityUnlocked(int required)
        {
            if (required <= _originIds.Length)
            {
                return;
            }

            int newCap = _originIds.Length;
            while (newCap < required)
            {
                newCap = newCap > int.MaxValue / 2 ? required : newCap * 2;
            }

            Array.Resize(ref _originIds, newCap);
            Array.Resize(ref _pathIds, newCap);
            Array.Resize(ref _byteStarts, newCap);
            Array.Resize(ref _byteSizes, newCap);
            Array.Resize(ref _classIds, newCap);
            Array.Resize(ref _nameIds, newCap);
            Array.Resize(ref _containerDirIds, newCap);
            Array.Resize(ref _containerLeafIds, newCap);
            Array.Resize(ref _containerPriorities, newCap);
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
            private byte[] _bytes;
            private int _byteCount;

            private int[] _offsets;
            private int[] _lengths;
            private int[] _hashes;
            private int[] _next;
            private int[] _buckets;
            private int _count;

            public int Count => _count;

            public Utf8StringPool(int initialStringCapacity, int initialByteCapacity)
            {
                int strCap = NextPowerOfTwo(Math.Max(64, initialStringCapacity));
                _bytes = new byte[Math.Max(1024, initialByteCapacity)];
                _offsets = new int[strCap];
                _lengths = new int[strCap];
                _hashes = new int[strCap];
                _next = new int[strCap];
                _buckets = new int[strCap];
                Array.Fill(_buckets, -1);

                // ID 0 is always string.Empty
                _offsets[0] = 0;
                _lengths[0] = 0;
                _hashes[0] = 0;
                _next[0] = -1;
                _count = 1;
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
                    return 0;

                int hash = ComputeUtf8Hash(utf8Span);
                int bucketMask = _buckets.Length - 1;
                int bucket = hash & bucketMask;

                for (int id = _buckets[bucket]; id != -1; id = _next[id])
                {
                    if (_hashes[id] == hash
                        && _lengths[id] == byteLen
                        && _bytes.AsSpan(_offsets[id], byteLen).SequenceEqual(utf8Span))
                    {
                        return id;
                    }
                }

                if (_count + 1 > (_buckets.Length * 3) >> 2)
                {
                    Rehash(_buckets.Length * 2);
                    bucket = hash & (_buckets.Length - 1);
                }

                int newId = _count++;
                EnsureStringCapacity(newId + 1);
                EnsureByteCapacity(_byteCount + byteLen);

                utf8Span.CopyTo(_bytes.AsSpan(_byteCount, byteLen));
                _offsets[newId] = _byteCount;
                _lengths[newId] = byteLen;
                _hashes[newId] = hash;
                _byteCount += byteLen;

                _next[newId] = _buckets[bucket];
                _buckets[bucket] = newId;
                return newId;
            }

            public string GetString(int id)
            {
                if (id <= 0 || id >= _count)
                {
                    return string.Empty;
                }

                int len = _lengths[id];
                if (len <= 0)
                {
                    return string.Empty;
                }

                return Encoding.UTF8.GetString(_bytes, _offsets[id], len);
            }

            public int GetUtf8Length(int id)
            {
                if (id <= 0 || id >= _count)
                {
                    return 0;
                }

                return _lengths[id];
            }

            public bool StartsWithTrimmedAsciiIgnoreCase(int id, ReadOnlySpan<byte> asciiPrefix)
            {
                if (id <= 0 || id >= _count)
                {
                    return false;
                }

                int len = _lengths[id];
                if (len < asciiPrefix.Length)
                {
                    return false;
                }

                ReadOnlySpan<byte> bytes = _bytes.AsSpan(_offsets[id], len);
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
                if (id <= 0 || id >= _count)
                {
                    return false;
                }

                int len = _lengths[id];
                if (len < asciiSuffix.Length)
                {
                    return false;
                }

                ReadOnlySpan<byte> tail = _bytes.AsSpan(_offsets[id] + len - asciiSuffix.Length, asciiSuffix.Length);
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
                if (id <= 0 || id >= _count)
                {
                    return false;
                }

                int len = _lengths[id];
                if (len < 7)
                {
                    return false;
                }

                ReadOnlySpan<byte> bytes = _bytes.AsSpan(_offsets[id], len);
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

                ReadOnlySpan<byte> prefixBytes = _bytes.AsSpan(_offsets[prefixId], _lengths[prefixId]);
                ReadOnlySpan<byte> leafBytes = _bytes.AsSpan(_offsets[leafId], _lengths[leafId]);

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

            private const int DefaultClearStringCapacity = 256;
            private const int DefaultClearByteCapacity = 4096;

            public void Clear()
            {
                int strCap = NextPowerOfTwo(DefaultClearStringCapacity);
                _bytes = new byte[DefaultClearByteCapacity];
                _byteCount = 0;
                _offsets = new int[strCap];
                _lengths = new int[strCap];
                _hashes = new int[strCap];
                _next = new int[strCap];
                _buckets = new int[strCap];
                Array.Fill(_buckets, -1);

                _offsets[0] = 0;
                _lengths[0] = 0;
                _hashes[0] = 0;
                _next[0] = -1;
                _count = 1;
            }

            public long EstimateMemoryBytes()
            {
                long total = _bytes.Length;
                total += (long)_offsets.Length * sizeof(int);
                total += (long)_lengths.Length * sizeof(int);
                total += (long)_hashes.Length * sizeof(int);
                total += (long)_next.Length * sizeof(int);
                total += (long)_buckets.Length * sizeof(int);
                return total;
            }

            private void EnsureStringCapacity(int required)
            {
                if (required <= _offsets.Length)
                {
                    return;
                }

                int newCap = _offsets.Length * 2;
                while (newCap < required)
                {
                    newCap *= 2;
                }

                Array.Resize(ref _offsets, newCap);
                Array.Resize(ref _lengths, newCap);
                Array.Resize(ref _hashes, newCap);
                Array.Resize(ref _next, newCap);
            }

            private void EnsureByteCapacity(int required)
            {
                if (required <= _bytes.Length)
                {
                    return;
                }

                int newCap = _bytes.Length * 2;
                while (newCap < required)
                {
                    newCap *= 2;
                }

                Array.Resize(ref _bytes, newCap);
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
