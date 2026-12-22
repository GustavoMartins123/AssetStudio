#nullable enable
using AssetStudio;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Models;

/// <summary>
/// Pure (UI-free) filtering and sorting engine for the asset list. Filtering is order-preserving and runs in parallel
/// over large snapshots; text matching operates directly on UTF-8 arena spans with ASCII fast paths.
/// </summary>
internal static class AssetListQuery
{
    internal const int ParallelFilterThreshold = 4096;
    internal const int FilterChunkSize = 2048;
    internal const int ParallelSortThreshold = 16384;

    private const int SmallTypeCacheSize = 512;
    private static readonly string?[] SmallNormalDisplayTypes = BuildSmallDisplayTypes(fbx: false);
    private static readonly string?[] SmallFbxDisplayTypes = BuildSmallDisplayTypes(fbx: true);
    private static readonly FrozenDictionary<ClassIDType, (string Normal, string Fbx)> SparseDisplayTypes = BuildSparseDisplayTypes();
    private static readonly ConcurrentDictionary<(int TypeId, bool IsFbx), string> UndefinedDisplayTypes = new();

    internal enum SortKey
    {
        None,
        PathID,
        FullSize,
        Container,
        DisplayType,
        Name,
    }

    internal static string GetCachedDisplayType(ClassIDType type, bool isFbx)
    {
        var id = (int)type;
        if ((uint)id < SmallTypeCacheSize)
        {
            var table = isFbx ? SmallFbxDisplayTypes : SmallNormalDisplayTypes;
            var cached = table[id];
            if (cached != null)
            {
                return cached;
            }
        }
        else if (SparseDisplayTypes.TryGetValue(type, out var pair))
        {
            return isFbx ? pair.Fbx : pair.Normal;
        }

        return UndefinedDisplayTypes.GetOrAdd(
            (id, isFbx),
            static key =>
            {
                var t = (ClassIDType)key.TypeId;
                var typeStr = AssetItem.GetCachedTypeString(t);
                return FormatDisplayType(t, typeStr, key.IsFbx);
            });
    }

    internal static string FormatDisplayType(ClassIDType type, string typeString, bool isFbx)
    {
        var display = type switch
        {
            ClassIDType.PrefabInstance => "Prefab (Composite)",
            ClassIDType.GameObject => "GameObject (Hierarchy Node)",
            ClassIDType.MonoBehaviour => "MonoBehaviour (Script Instance)",
            ClassIDType.Mesh => "Mesh (Geometry)",
            ClassIDType.Material => "Material (Shader Settings)",
            _ when IsComponentType(type) => $"{typeString} (Component)",
            _ => typeString
        };

        return isFbx ? $"{display} (FBX sub-asset)" : display;
    }

    private static bool IsComponentType(ClassIDType type)
    {
        return type is ClassIDType.Transform
            or ClassIDType.MeshRenderer
            or ClassIDType.MeshFilter
            or ClassIDType.SkinnedMeshRenderer
            or ClassIDType.Animator
            or ClassIDType.Animation
            or ClassIDType.Component
            or ClassIDType.RectTransform
            or ClassIDType.Behaviour
            or ClassIDType.MonoBehaviour;
    }

    private static string?[] BuildSmallDisplayTypes(bool fbx)
    {
        var table = new string?[SmallTypeCacheSize];
        foreach (ClassIDType value in Enum.GetValues<ClassIDType>())
        {
            var id = (int)value;
            if ((uint)id < SmallTypeCacheSize && table[id] == null)
            {
                var baseTypeStr = AssetItem.GetCachedTypeString(value);
                table[id] = FormatDisplayType(value, baseTypeStr, fbx);
            }
        }

        return table;
    }

    private static FrozenDictionary<ClassIDType, (string Normal, string Fbx)> BuildSparseDisplayTypes()
    {
        var map = new Dictionary<ClassIDType, (string Normal, string Fbx)>();
        foreach (ClassIDType value in Enum.GetValues<ClassIDType>())
        {
            var id = (int)value;
            if ((uint)id >= SmallTypeCacheSize && !map.ContainsKey(value))
            {
                var baseTypeStr = AssetItem.GetCachedTypeString(value);
                map[value] = (
                    FormatDisplayType(value, baseTypeStr, isFbx: false),
                    FormatDisplayType(value, baseTypeStr, isFbx: true));
            }
        }

        return map.ToFrozenDictionary();
    }

    internal sealed class TextFilter
    {
        private readonly string _text;
        private readonly byte[] _upperAsciiNeedle;
        private readonly bool _isAsciiNeedle;
        private readonly TextFilter[]? _subTerms;
        private readonly ConcurrentDictionary<ClassIDType, bool> _normalTypeMatchCache = new();
        private readonly ConcurrentDictionary<ClassIDType, bool> _fbxTypeMatchCache = new();

        private TextFilter(string text, TextFilter[]? subTerms = null)
        {
            _text = text;
            _subTerms = subTerms;
            if (IsAllAscii(text.AsSpan()))
            {
                var bytes = new byte[text.Length];
                for (var i = 0; i < text.Length; i++)
                {
                    var c = text[i];
                    bytes[i] = (uint)(c - 'a') <= ('z' - 'a') ? (byte)(c - 32) : (byte)c;
                }

                _upperAsciiNeedle = bytes;
                _isAsciiNeedle = true;
            }
            else
            {
                _upperAsciiNeedle = Array.Empty<byte>();
                _isAsciiNeedle = false;
            }
        }

        private static bool IsAllAscii(ReadOnlySpan<char> value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] >= 0x80)
                {
                    return false;
                }
            }

            return true;
        }

        public static TextFilter? Create(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            TextFilter[]? subTerms = null;
            if (text.AsSpan().IndexOfAny(' ', '\t') >= 0)
            {
                var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1)
                {
                    subTerms = new TextFilter[parts.Length];
                    for (var i = 0; i < parts.Length; i++)
                    {
                        subTerms[i] = new TextFilter(parts[i]);
                    }
                }
            }

            return new TextFilter(text, subTerms);
        }

        public bool Matches(AssetItem item)
        {
            if (MatchesSingleNeedle(item))
            {
                return true;
            }

            if (_subTerms == null)
            {
                return false;
            }

            for (var i = 0; i < _subTerms.Length; i++)
            {
                if (!_subTerms[i].MatchesSingleNeedle(item))
                {
                    return false;
                }
            }

            return true;
        }

        private bool MatchesSingleNeedle(AssetItem item)
        {
            if (Has(item.Name) || Has(item.Container) || Has(item.TypeString))
            {
                return true;
            }

            var displayType = item.DisplayType;
            if (!ReferenceEquals(displayType, item.TypeString) && Has(displayType))
            {
                return true;
            }

            Span<char> pathIdBuffer = stackalloc char[32];
            item.TryGetPathIDSearchSpan(pathIdBuffer, out var pathIdSpan);
            return !pathIdSpan.IsEmpty && pathIdSpan.Contains(_text.AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        public bool Matches(AssetIndexArena arena, int arenaIndex)
        {
            return arena.ExecuteReadLocked(
                (Self: this, ArenaIndex: arenaIndex),
                static (view, state) => state.Self.Matches(view, state.ArenaIndex, view.GetType(state.ArenaIndex)));
        }

        internal bool Matches(AssetIndexArena arena, int arenaIndex, ClassIDType type)
        {
            return arena.ExecuteReadLocked(
                (Self: this, ArenaIndex: arenaIndex, Type: type),
                static (view, state) => state.Self.Matches(view, state.ArenaIndex, state.Type));
        }

        internal bool Matches(AssetIndexArena.ArenaReadView view, int arenaIndex, ClassIDType type)
        {
            if (MatchesSingleNeedle(view, arenaIndex, type))
            {
                return true;
            }

            if (_subTerms == null)
            {
                return false;
            }

            for (var i = 0; i < _subTerms.Length; i++)
            {
                if (!_subTerms[i].MatchesSingleNeedle(view, arenaIndex, type))
                {
                    return false;
                }
            }

            return true;
        }

        private bool MatchesSingleNeedle(AssetIndexArena.ArenaReadView view, int arenaIndex, ClassIDType type)
        {
            if (_normalTypeMatchCache.GetOrAdd(type, static (t, self) => self.EvaluateNormalTypeMatch(t), this))
            {
                return true;
            }

            ReadOnlySpan<byte> upperAsciiNeedle = _upperAsciiNeedle;
            ReadOnlySpan<char> charNeedle = _text.AsSpan();
            if (view.NameContainsOrdinalIgnoreCase(arenaIndex, upperAsciiNeedle, charNeedle, _isAsciiNeedle))
            {
                return true;
            }

            if (view.ContainerContainsOrdinalIgnoreCase(arenaIndex, upperAsciiNeedle, charNeedle, _isAsciiNeedle))
            {
                return true;
            }

            if (view.ContainerContainsFbxSegment(arenaIndex)
                && _fbxTypeMatchCache.GetOrAdd(type, static (t, self) => self.EvaluateFbxTypeMatch(t), this))
            {
                return true;
            }

            Span<char> pathIdBuffer = stackalloc char[32];
            var pathId = view.GetPathId(arenaIndex);
            if (pathId.TryFormat(pathIdBuffer, out var written, provider: CultureInfo.InvariantCulture))
            {
                return pathIdBuffer.Slice(0, written).Contains(charNeedle, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private bool EvaluateNormalTypeMatch(ClassIDType type)
        {
            var typeString = AssetItem.GetCachedTypeString(type);
            if (Has(typeString))
            {
                return true;
            }

            var normalDisplayType = GetCachedDisplayType(type, isFbx: false);
            return !ReferenceEquals(normalDisplayType, typeString) && Has(normalDisplayType);
        }

        private bool EvaluateFbxTypeMatch(ClassIDType type)
        {
            return Has(GetCachedDisplayType(type, isFbx: true));
        }

        private bool Has(string? value)
        {
            return !string.IsNullOrEmpty(value) && value.AsSpan().Contains(_text.AsSpan(), StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static bool MatchesClassFilter(AssetItem item, AssetClassItem classFilter)
    {
        return (int)item.Type == classFilter.ClassID
            && string.Equals(
                item.SourceFile?.unityVersion ?? string.Empty,
                classFilter.UnityVersion ?? string.Empty,
                StringComparison.Ordinal);
    }

    internal static bool MatchesClassFilter(AssetIndexArena arena, int arenaIndex, AssetClassItem classFilter)
    {
        return arena.ExecuteReadLocked(
            (ArenaIndex: arenaIndex, ClassFilter: classFilter),
            static (view, state) => MatchesClassFilter(view, state.ArenaIndex, view.GetType(state.ArenaIndex), state.ClassFilter));
    }

    private static bool MatchesClassFilter(
        AssetIndexArena.ArenaReadView view,
        int arenaIndex,
        ClassIDType type,
        AssetClassItem classFilter)
    {
        if ((int)type != classFilter.ClassID)
        {
            return false;
        }

        return string.Equals(
            view.GetSourceFile(arenaIndex)?.unityVersion ?? string.Empty,
            classFilter.UnityVersion ?? string.Empty,
            StringComparison.Ordinal);
    }

    internal static bool AcceptsArena(
        AssetIndexArena arena,
        int arenaIndex,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        TextFilter? textFilter)
    {
        return arena.ExecuteReadLocked(
            (ArenaIndex: arenaIndex, ClassFilter: classFilter, SelectedTypes: selectedTypes, TextFilter: textFilter),
            static (view, state) => AcceptsArenaView(view, state.ArenaIndex, state.ClassFilter, state.SelectedTypes, state.TextFilter));
    }

    private static bool AcceptsArenaView(
        AssetIndexArena.ArenaReadView view,
        int arenaIndex,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        TextFilter? textFilter)
    {
        var type = view.GetType(arenaIndex);
        if (classFilter != null)
        {
            if (!MatchesClassFilter(view, arenaIndex, type, classFilter))
            {
                return false;
            }
        }
        else if (selectedTypes != null)
        {
            if (selectedTypes.Count == 0 || !selectedTypes.Contains(type))
            {
                return false;
            }
        }

        return textFilter == null || textFilter.Matches(view, arenaIndex, type);
    }

    internal static int[] FilterArena(
        AssetIndexArena arena,
        ReadOnlySpan<int> sourceIndices,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        string? filterText,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(arena);
        var count = sourceIndices.Length;
        if (count == 0)
        {
            return Array.Empty<int>();
        }

        var textFilter = TextFilter.Create(filterText);
        if (classFilter == null && selectedTypes == null && textFilter == null)
        {
            token.ThrowIfCancellationRequested();
            return sourceIndices.ToArray();
        }

        if (classFilter == null && selectedTypes != null && selectedTypes.Count == 0)
        {
            token.ThrowIfCancellationRequested();
            return Array.Empty<int>();
        }

        var rented = ArrayPool<int>.Shared.Rent(count);
        try
        {
            sourceIndices.CopyTo(rented);
            return FilterArenaCore(arena, rented, count, classFilter, selectedTypes, textFilter, token);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    internal static int[] FilterArena(
        AssetIndexArena arena,
        int[] sourceIndices,
        int sourceCount,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        string? filterText,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(sourceIndices);
        if (sourceCount <= 0)
        {
            return Array.Empty<int>();
        }

        var textFilter = TextFilter.Create(filterText);
        if (classFilter == null && selectedTypes == null && textFilter == null)
        {
            token.ThrowIfCancellationRequested();
            var copy = new int[sourceCount];
            Array.Copy(sourceIndices, copy, sourceCount);
            return copy;
        }

        if (classFilter == null && selectedTypes != null && selectedTypes.Count == 0)
        {
            token.ThrowIfCancellationRequested();
            return Array.Empty<int>();
        }

        return FilterArenaCore(arena, sourceIndices, sourceCount, classFilter, selectedTypes, textFilter, token);
    }

    private static int[] FilterArenaCore(
        AssetIndexArena arena,
        int[] sourceIndices,
        int sourceCount,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        TextFilter? textFilter,
        CancellationToken token)
    {
        const int lockChunkSize = 4096;
        var matchBuffer = ArrayPool<int>.Shared.Rent(sourceCount);
        try
        {
            var matchCount = 0;
            for (var start = 0; start < sourceCount; start += lockChunkSize)
            {
                token.ThrowIfCancellationRequested();
                var end = Math.Min(sourceCount, start + lockChunkSize);
                matchCount = arena.ExecuteReadLocked(
                    (SourceIndices: sourceIndices, Start: start, End: end, MatchBuffer: matchBuffer, MatchCount: matchCount, ClassFilter: classFilter, SelectedTypes: selectedTypes, TextFilter: textFilter),
                    static (view, state) =>
                    {
                        var write = state.MatchCount;
                        var src = state.SourceIndices;
                        var dst = state.MatchBuffer;
                        for (var i = state.Start; i < state.End; i++)
                        {
                            var idx = src[i];
                            if (AcceptsArenaView(view, idx, state.ClassFilter, state.SelectedTypes, state.TextFilter))
                            {
                                dst[write++] = idx;
                            }
                        }

                        return write;
                    });
            }

            if (matchCount == 0)
            {
                return Array.Empty<int>();
            }

            var result = new int[matchCount];
            Array.Copy(matchBuffer, result, matchCount);
            return result;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(matchBuffer);
        }
    }

    internal static void SortArenaInPlace(AssetIndexArena arena, int[] indices, string? sortMember, bool descending)
    {
        SortArenaInPlace(arena, indices, indices?.Length ?? 0, sortMember, descending);
    }

    internal static void SortArenaInPlace(
        AssetIndexArena arena,
        int[] indices,
        int count,
        string? sortMember,
        bool descending)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(indices);
        if (count <= 1 || string.IsNullOrEmpty(sortMember))
        {
            return;
        }

        var key = ResolveSortKey(sortMember);
        arena.ExecuteReadLocked(
            (Indices: indices, Count: count, Key: key, Descending: descending),
            static (view, state) => SortArenaInPlaceCore(view, state.Indices, state.Count, state.Key, state.Descending));
    }

    private static void SortArenaInPlaceCore(
        AssetIndexArena.ArenaReadView view,
        int[] indices,
        int count,
        SortKey key,
        bool descending)
    {
        var slots = ArrayPool<int>.Shared.Rent(count);
        var scratchSlots = ArrayPool<int>.Shared.Rent(count);
        var reordered = ArrayPool<int>.Shared.Rent(count);
        var pathIds = ArrayPool<long>.Shared.Rent(count);
        long[]? numericKeys = null;
        int[]? nameIds = null;
        int[]? containerDirIds = null;
        int[]? containerLeafIds = null;
        string[]? displayKeys = null;

        try
        {
            for (var i = 0; i < count; i++)
            {
                slots[i] = i;
                pathIds[i] = view.GetPathId(indices[i]);
            }

            Comparison<int> comparison;
            switch (key)
            {
                case SortKey.PathID:
                    comparison = (l, r) =>
                    {
                        var cmp = pathIds[l].CompareTo(pathIds[r]);
                        if (descending) cmp = -cmp;
                        if (cmp != 0) return cmp;
                        return CompareArenaTieBreak(view, indices[l], indices[r], pathIds[l], pathIds[r]);
                    };
                    break;

                case SortKey.FullSize:
                    numericKeys = ArrayPool<long>.Shared.Rent(count);
                    for (var i = 0; i < count; i++)
                    {
                        numericKeys[i] = view.GetByteSize(indices[i]);
                    }
                    var sizesRef = numericKeys;
                    comparison = (l, r) =>
                    {
                        var cmp = sizesRef[l].CompareTo(sizesRef[r]);
                        if (descending) cmp = -cmp;
                        if (cmp != 0) return cmp;
                        return CompareArenaTieBreak(view, indices[l], indices[r], pathIds[l], pathIds[r]);
                    };
                    break;

                case SortKey.Name:
                    nameIds = ArrayPool<int>.Shared.Rent(count);
                    for (var i = 0; i < count; i++)
                    {
                        nameIds[i] = view.GetNameId(indices[i]);
                    }
                    var namesRef = nameIds;
                    comparison = (l, r) =>
                    {
                        var cmp = view.CompareNameIdsOrdinalIgnoreCase(namesRef[l], namesRef[r]);
                        if (descending) cmp = -cmp;
                        if (cmp != 0) return cmp;
                        return CompareArenaTieBreakWithNameIds(view, indices[l], indices[r], pathIds[l], pathIds[r], namesRef[l], namesRef[r]);
                    };
                    break;

                case SortKey.Container:
                    containerDirIds = ArrayPool<int>.Shared.Rent(count);
                    containerLeafIds = ArrayPool<int>.Shared.Rent(count);
                    for (var i = 0; i < count; i++)
                    {
                        var idx = indices[i];
                        containerDirIds[i] = view.GetContainerDirId(idx);
                        containerLeafIds[i] = view.GetContainerLeafId(idx);
                    }
                    var dirsRef = containerDirIds;
                    var leavesRef = containerLeafIds;
                    comparison = (l, r) =>
                    {
                        var cmp = view.CompareContainerIdsOrdinalIgnoreCase(dirsRef[l], leavesRef[l], dirsRef[r], leavesRef[r]);
                        if (descending) cmp = -cmp;
                        if (cmp != 0) return cmp;
                        return CompareArenaTieBreak(view, indices[l], indices[r], pathIds[l], pathIds[r]);
                    };
                    break;

                case SortKey.DisplayType:
                    displayKeys = ArrayPool<string>.Shared.Rent(count);
                    for (var i = 0; i < count; i++)
                    {
                        var idx = indices[i];
                        var type = view.GetType(idx);
                        var isFbx = view.ContainerContainsFbxSegment(idx);
                        displayKeys[i] = GetCachedDisplayType(type, isFbx);
                    }
                    var displayRef = displayKeys;
                    comparison = (l, r) =>
                    {
                        var cmp = CompareNullableText(displayRef[l], displayRef[r]);
                        if (descending) cmp = -cmp;
                        if (cmp != 0) return cmp;
                        return CompareArenaTieBreak(view, indices[l], indices[r], pathIds[l], pathIds[r]);
                    };
                    break;

                default:
                    comparison = (l, r) => CompareArenaTieBreak(view, indices[l], indices[r], pathIds[l], pathIds[r]);
                    break;
            }

            if (count < ParallelSortThreshold)
            {
                new Span<int>(slots, 0, count).Sort(comparison);
            }
            else
            {
                ParallelSortIntCore(slots, scratchSlots, count, comparison);
            }

            for (var i = 0; i < count; i++)
            {
                reordered[i] = indices[slots[i]];
            }

            Array.Copy(reordered, 0, indices, 0, count);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(slots);
            ArrayPool<int>.Shared.Return(scratchSlots);
            ArrayPool<int>.Shared.Return(reordered);
            ArrayPool<long>.Shared.Return(pathIds);
            if (numericKeys != null)
            {
                ArrayPool<long>.Shared.Return(numericKeys);
            }
            if (nameIds != null)
            {
                ArrayPool<int>.Shared.Return(nameIds);
            }
            if (containerDirIds != null)
            {
                ArrayPool<int>.Shared.Return(containerDirIds);
            }
            if (containerLeafIds != null)
            {
                ArrayPool<int>.Shared.Return(containerLeafIds);
            }
            if (displayKeys != null)
            {
                ArrayPool<string>.Shared.Return(displayKeys, clearArray: true);
            }
        }
    }

    internal static void MergeSortedBatch(
        List<AssetItem> sortedExisting,
        List<AssetItem> incomingUnsorted,
        string? sortMember,
        bool descending)
    {
        ArgumentNullException.ThrowIfNull(sortedExisting);
        if (incomingUnsorted == null || incomingUnsorted.Count == 0)
        {
            return;
        }

        if (string.IsNullOrEmpty(sortMember))
        {
            sortedExisting.AddRange(incomingUnsorted);
            return;
        }

        SortInPlace(incomingUnsorted, sortMember, descending);

        var existingCount = sortedExisting.Count;
        var incomingCount = incomingUnsorted.Count;
        if (existingCount == 0)
        {
            sortedExisting.AddRange(incomingUnsorted);
            return;
        }

        var key = ResolveSortKey(sortMember);
        if (Compare(sortedExisting[existingCount - 1], incomingUnsorted[0], key, descending) <= 0)
        {
            sortedExisting.AddRange(incomingUnsorted);
            return;
        }

        CollectionsMarshal.SetCount(sortedExisting, existingCount + incomingCount);
        var dst = CollectionsMarshal.AsSpan(sortedExisting);
        var batch = CollectionsMarshal.AsSpan(incomingUnsorted);

        var i = existingCount - 1;
        var j = incomingCount - 1;
        var write = existingCount + incomingCount - 1;

        while (i >= 0 && j >= 0)
        {
            if (Compare(dst[i], batch[j], key, descending) > 0)
            {
                dst[write--] = dst[i--];
            }
            else
            {
                dst[write--] = batch[j--];
            }
        }

        while (j >= 0)
        {
            dst[write--] = batch[j--];
        }
    }

    internal static int[] MergeSortedArenaBatch(
        AssetIndexArena arena,
        int[] sortedExisting,
        int existingCount,
        int[] incomingUnsorted,
        int incomingCount,
        string? sortMember,
        bool descending)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(sortedExisting);
        ArgumentNullException.ThrowIfNull(incomingUnsorted);

        var totalCount = existingCount + incomingCount;
        if (totalCount == 0)
        {
            return Array.Empty<int>();
        }

        if (incomingCount == 0)
        {
            var copy = new int[existingCount];
            Array.Copy(sortedExisting, copy, existingCount);
            return copy;
        }

        if (string.IsNullOrEmpty(sortMember))
        {
            var mergedUnsorted = new int[totalCount];
            if (existingCount > 0)
            {
                Array.Copy(sortedExisting, 0, mergedUnsorted, 0, existingCount);
            }
            Array.Copy(incomingUnsorted, 0, mergedUnsorted, existingCount, incomingCount);
            return mergedUnsorted;
        }

        var key = ResolveSortKey(sortMember);
        var incomingCopy = ArrayPool<int>.Shared.Rent(incomingCount);
        try
        {
            Array.Copy(incomingUnsorted, incomingCopy, incomingCount);
            if (existingCount == 0)
            {
                if (incomingCount > 1)
                {
                    arena.ExecuteReadLocked(
                        (IncomingCopy: incomingCopy, IncomingCount: incomingCount, Key: key, Descending: descending),
                        static (view, state) => SortArenaInPlaceCore(view, state.IncomingCopy, state.IncomingCount, state.Key, state.Descending));
                }

                var exact = new int[incomingCount];
                Array.Copy(incomingCopy, exact, incomingCount);
                return exact;
            }

            var merged = new int[totalCount];
            arena.ExecuteReadLocked(
                (SortedExisting: sortedExisting, ExistingCount: existingCount, IncomingCopy: incomingCopy, IncomingCount: incomingCount, Merged: merged, Key: key, Descending: descending),
                static (view, state) =>
                {
                    if (state.IncomingCount > 1)
                    {
                        SortArenaInPlaceCore(view, state.IncomingCopy, state.IncomingCount, state.Key, state.Descending);
                    }

                    var incomingPathIds = ArrayPool<long>.Shared.Rent(state.IncomingCount);
                    long[]? incomingNums = null;
                    int[]? incomingNameIds = null;
                    int[]? incomingDirIds = null;
                    int[]? incomingLeafIds = null;
                    string[]? incomingTexts = null;

                    try
                    {
                        for (var j = 0; j < state.IncomingCount; j++)
                        {
                            incomingPathIds[j] = view.GetPathId(state.IncomingCopy[j]);
                        }

                        if (state.Key == SortKey.FullSize)
                        {
                            incomingNums = ArrayPool<long>.Shared.Rent(state.IncomingCount);
                            for (var j = 0; j < state.IncomingCount; j++)
                            {
                                incomingNums[j] = view.GetByteSize(state.IncomingCopy[j]);
                            }
                        }
                        else if (state.Key == SortKey.Name)
                        {
                            incomingNameIds = ArrayPool<int>.Shared.Rent(state.IncomingCount);
                            for (var j = 0; j < state.IncomingCount; j++)
                            {
                                incomingNameIds[j] = view.GetNameId(state.IncomingCopy[j]);
                            }
                        }
                        else if (state.Key == SortKey.Container)
                        {
                            incomingDirIds = ArrayPool<int>.Shared.Rent(state.IncomingCount);
                            incomingLeafIds = ArrayPool<int>.Shared.Rent(state.IncomingCount);
                            for (var j = 0; j < state.IncomingCount; j++)
                            {
                                var incIdx = state.IncomingCopy[j];
                                incomingDirIds[j] = view.GetContainerDirId(incIdx);
                                incomingLeafIds[j] = view.GetContainerLeafId(incIdx);
                            }
                        }
                        else if (state.Key == SortKey.DisplayType)
                        {
                            incomingTexts = ArrayPool<string>.Shared.Rent(state.IncomingCount);
                            for (var j = 0; j < state.IncomingCount; j++)
                            {
                                var incIdx = state.IncomingCopy[j];
                                incomingTexts[j] = GetCachedDisplayType(view.GetType(incIdx), view.ContainerContainsFbxSegment(incIdx));
                            }
                        }

                        if (CompareExistingToIncoming(
                            view,
                            state.SortedExisting[state.ExistingCount - 1],
                            state.IncomingCopy[0],
                            incomingPathIds[0],
                            incomingNums != null ? incomingNums[0] : 0L,
                            incomingNameIds != null ? incomingNameIds[0] : 0,
                            incomingDirIds != null ? incomingDirIds[0] : 0,
                            incomingLeafIds != null ? incomingLeafIds[0] : 0,
                            incomingTexts != null ? incomingTexts[0] : null,
                            state.Key,
                            state.Descending) <= 0)
                        {
                            Array.Copy(state.SortedExisting, 0, state.Merged, 0, state.ExistingCount);
                            Array.Copy(state.IncomingCopy, 0, state.Merged, state.ExistingCount, state.IncomingCount);
                            return;
                        }

                        int ei = 0, w = 0;
                        for (var ij = 0; ij < state.IncomingCount; ij++)
                        {
                            var incIdx = state.IncomingCopy[ij];
                            var incPathId = incomingPathIds[ij];
                            var incNum = incomingNums != null ? incomingNums[ij] : 0L;
                            var incNameId = incomingNameIds != null ? incomingNameIds[ij] : 0;
                            var incDirId = incomingDirIds != null ? incomingDirIds[ij] : 0;
                            var incLeafId = incomingLeafIds != null ? incomingLeafIds[ij] : 0;
                            var incText = incomingTexts != null ? incomingTexts[ij] : null;

                            if (ei >= state.ExistingCount)
                            {
                                var remIncoming = state.IncomingCount - ij;
                                Array.Copy(state.IncomingCopy, ij, state.Merged, w, remIncoming);
                                w += remIncoming;
                                break;
                            }

                            if (CompareExistingToIncoming(view, state.SortedExisting[ei], incIdx, incPathId, incNum, incNameId, incDirId, incLeafId, incText, state.Key, state.Descending) <= 0)
                            {
                                var maxOffset = state.ExistingCount - ei;
                                var prevOffset = 0;
                                var offset = 1;
                                while (offset < maxOffset)
                                {
                                    if (CompareExistingToIncoming(view, state.SortedExisting[ei + offset], incIdx, incPathId, incNum, incNameId, incDirId, incLeafId, incText, state.Key, state.Descending) > 0)
                                    {
                                        break;
                                    }

                                    prevOffset = offset;
                                    offset = offset > (int.MaxValue - 1) >> 1 ? maxOffset : (offset << 1) + 1;
                                }

                                var lo = ei + prevOffset + 1;
                                var hi = ei + Math.Min(offset, maxOffset);
                                while (lo < hi)
                                {
                                    var mid = lo + ((hi - lo) >> 1);
                                    if (CompareExistingToIncoming(view, state.SortedExisting[mid], incIdx, incPathId, incNum, incNameId, incDirId, incLeafId, incText, state.Key, state.Descending) > 0)
                                    {
                                        hi = mid;
                                    }
                                    else
                                    {
                                        lo = mid + 1;
                                    }
                                }

                                var copyLen = lo - ei;
                                if (copyLen > 0)
                                {
                                    Array.Copy(state.SortedExisting, ei, state.Merged, w, copyLen);
                                    w += copyLen;
                                    ei = lo;
                                }
                            }

                            state.Merged[w++] = incIdx;
                        }

                        if (ei < state.ExistingCount)
                        {
                            Array.Copy(state.SortedExisting, ei, state.Merged, w, state.ExistingCount - ei);
                        }
                    }
                    finally
                    {
                        ArrayPool<long>.Shared.Return(incomingPathIds);
                        if (incomingNums != null) ArrayPool<long>.Shared.Return(incomingNums);
                        if (incomingNameIds != null) ArrayPool<int>.Shared.Return(incomingNameIds);
                        if (incomingDirIds != null) ArrayPool<int>.Shared.Return(incomingDirIds);
                        if (incomingLeafIds != null) ArrayPool<int>.Shared.Return(incomingLeafIds);
                        if (incomingTexts != null) ArrayPool<string>.Shared.Return(incomingTexts, clearArray: true);
                    }
                });

            return merged;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(incomingCopy);
        }
    }

    private static int CompareExistingToIncoming(
        AssetIndexArena.ArenaReadView view,
        int existingIdx,
        int incomingIdx,
        long incomingPathId,
        long incomingNum,
        int incomingNameId,
        int incomingDirId,
        int incomingLeafId,
        string? incomingText,
        SortKey key,
        bool descending)
    {
        long existingPathId;
        int cmp;
        switch (key)
        {
            case SortKey.PathID:
                existingPathId = view.GetPathId(existingIdx);
                cmp = existingPathId.CompareTo(incomingPathId);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);

            case SortKey.FullSize:
                cmp = view.GetByteSize(existingIdx).CompareTo(incomingNum);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);

            case SortKey.Name:
                var existingNameId = view.GetNameId(existingIdx);
                cmp = view.CompareNameIdsOrdinalIgnoreCase(existingNameId, incomingNameId);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreakWithNameIds(view, existingIdx, incomingIdx, existingPathId, incomingPathId, existingNameId, incomingNameId);

            case SortKey.Container:
                cmp = view.CompareContainerIdsOrdinalIgnoreCase(
                    view.GetContainerDirId(existingIdx),
                    view.GetContainerLeafId(existingIdx),
                    incomingDirId,
                    incomingLeafId);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);

            case SortKey.DisplayType:
                var existingDisplay = GetCachedDisplayType(view.GetType(existingIdx), view.ContainerContainsFbxSegment(existingIdx));
                cmp = CompareNullableText(existingDisplay, incomingText);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);

            default:
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);
        }
    }

    internal static List<AssetClassItem> BuildArenaAssetClassItems(AssetIndexArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        var countsByType = arena.ExecuteReadLocked(
            0,
            static (view, _) =>
            {
                var count = view.Count;
                if (count == 0)
                {
                    return (Dictionary<ClassIDType, int>?)null;
                }

                var counts = new Dictionary<ClassIDType, int>(64);
                for (var i = 0; i < count; i++)
                {
                    var type = view.GetType(i);
                    ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, type, out bool _);
                    entry++;
                }

                return counts;
            });

        if (countsByType == null || countsByType.Count == 0)
        {
            return new List<AssetClassItem>();
        }

        var items = new List<AssetClassItem>(countsByType.Count);
        foreach (var kvp in countsByType)
        {
            var classId = (int)kvp.Key;
            var name = AssetItem.GetCachedTypeString(kvp.Key);
            items.Add(new AssetClassItem
            {
                ClassID = classId,
                Name = name,
                Namespace = string.Empty,
                Assembly = string.Empty,
                UnityVersion = string.Empty,
                SourceFile = "Project Index",
                ObjectCount = kvp.Value,
                SourceKind = "Indexed",
                SerializedType = new SerializedType
                {
                    classID = classId,
                    m_KlassName = name
                }
            });
        }

        items.Sort(static (a, b) =>
        {
            var cmp = string.Compare(a.UnityVersion, b.UnityVersion, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp;
            cmp = a.ClassID.CompareTo(b.ClassID);
            if (cmp != 0) return cmp;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return items;
    }

    private static int CompareArenaTieBreak(AssetIndexArena.ArenaReadView view, int leftArenaIndex, int rightArenaIndex, long leftPathId, long rightPathId)
    {
        var cmp = leftPathId.CompareTo(rightPathId);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = CompareArenaOrdinal(leftArenaIndex, rightArenaIndex);
        if (cmp != 0)
        {
            return cmp;
        }

        return view.CompareNameOrdinalIgnoreCase(leftArenaIndex, rightArenaIndex);
    }

    private static int CompareArenaTieBreakWithNameIds(
        AssetIndexArena.ArenaReadView view,
        int leftArenaIndex,
        int rightArenaIndex,
        long leftPathId,
        long rightPathId,
        int leftNameId,
        int rightNameId)
    {
        var cmp = leftPathId.CompareTo(rightPathId);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = CompareArenaOrdinal(leftArenaIndex, rightArenaIndex);
        if (cmp != 0)
        {
            return cmp;
        }

        return view.CompareNameIdsOrdinalIgnoreCase(leftNameId, rightNameId);
    }

    private static int CompareArenaOrdinal(int leftOrdinal, int rightOrdinal)
    {
        if (leftOrdinal == rightOrdinal)
        {
            return 0;
        }

        Span<char> leftBuf = stackalloc char[16];
        Span<char> rightBuf = stackalloc char[16];
        leftBuf[0] = ' ';
        leftBuf[1] = '#';
        rightBuf[0] = ' ';
        rightBuf[1] = '#';

        if (leftOrdinal.TryFormat(leftBuf.Slice(2), out var leftLen, provider: CultureInfo.InvariantCulture)
            && rightOrdinal.TryFormat(rightBuf.Slice(2), out var rightLen, provider: CultureInfo.InvariantCulture))
        {
            return leftBuf.Slice(0, 2 + leftLen).CompareTo(rightBuf.Slice(0, 2 + rightLen), StringComparison.OrdinalIgnoreCase);
        }

        return leftOrdinal.CompareTo(rightOrdinal);
    }

    private static void ParallelSortIntCore(int[] items, int[] scratch, int n, Comparison<int> comparison)
    {
        var parts = Math.Min(Environment.ProcessorCount, n / 4096);
        if (parts < 2)
        {
            new Span<int>(items, 0, n).Sort(comparison);
            return;
        }

        var bounds = ArrayPool<int>.Shared.Rent(parts + 1);
        var nextRuns = ArrayPool<int>.Shared.Rent(((parts + 1) / 2) + 1);
        try
        {
            for (var i = 0; i <= parts; i++)
            {
                bounds[i] = (int)((long)n * i / parts);
            }

            Parallel.For(0, parts, i =>
            {
                new Span<int>(items, bounds[i], bounds[i + 1] - bounds[i]).Sort(comparison);
            });

            var src = items;
            var dst = scratch;
            var runs = bounds;
            var nextBuf = nextRuns;
            var runLen = parts + 1;
            while (runLen > 2)
            {
                var runCount = runLen - 1;
                var pairs = (runCount + 1) / 2;
                var from = src;
                var to = dst;
                var currentRuns = runs;
                Parallel.For(0, pairs, p =>
                {
                    var a = currentRuns[2 * p];
                    var b = currentRuns[Math.Min(2 * p + 1, runCount)];
                    var c = currentRuns[Math.Min(2 * p + 2, runCount)];
                    MergeInts(from, a, b, c, to, comparison);
                });

                for (var p = 0; p < pairs; p++)
                {
                    nextBuf[p] = currentRuns[2 * p];
                }

                nextBuf[pairs] = n;
                runLen = pairs + 1;
                (runs, nextBuf) = (nextBuf, runs);
                (src, dst) = (dst, src);
            }

            if (!ReferenceEquals(src, items))
            {
                Array.Copy(src, items, n);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(bounds);
            ArrayPool<int>.Shared.Return(nextRuns);
        }
    }

    private static void MergeInts(int[] source, int start, int mid, int end, int[] target, Comparison<int> comparison)
    {
        int i = start, j = mid, k = start;
        while (i < mid && j < end)
        {
            target[k++] = comparison(source[i], source[j]) <= 0 ? source[i++] : source[j++];
        }

        while (i < mid)
        {
            target[k++] = source[i++];
        }

        while (j < end)
        {
            target[k++] = source[j++];
        }
    }

    private static bool Accepts(AssetItem? x, AssetClassItem? classFilter, HashSet<ClassIDType>? selectedTypes, TextFilter? textFilter)
    {
        if (x == null)
        {
            return false;
        }

        if (classFilter != null)
        {
            if (!MatchesClassFilter(x, classFilter))
            {
                return false;
            }
        }
        else if (selectedTypes != null)
        {
            if (selectedTypes.Count == 0 || !selectedTypes.Contains(x.Type))
            {
                return false;
            }
        }

        return textFilter == null || textFilter.Matches(x);
    }

    /// <summary>Filters <paramref name="snapshot"/> preserving relative order (deterministic).</summary>
    internal static List<AssetItem> Filter(
        IReadOnlyList<AssetItem?> snapshot,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        string? filterText,
        CancellationToken token)
    {
        var textFilter = TextFilter.Create(filterText);
        var count = snapshot.Count;
        var arraySnapshot = snapshot as AssetItem?[];

        if (count < ParallelFilterThreshold)
        {
            var matches = new List<AssetItem>();
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var x = arraySnapshot != null ? arraySnapshot[i] : snapshot[i];
                if (Accepts(x, classFilter, selectedTypes, textFilter))
                {
                    matches.Add(x!);
                }
            }

            return matches;
        }

        var chunkCount = (count + FilterChunkSize - 1) / FilterChunkSize;
        var chunkResults = new List<AssetItem>[chunkCount];
        var options = new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1),
        };

        Parallel.For(0, chunkCount, options, chunk =>
        {
            token.ThrowIfCancellationRequested();
            var start = chunk * FilterChunkSize;
            var end = Math.Min(count, start + FilterChunkSize);
            var local = new List<AssetItem>();
            for (var i = start; i < end; i++)
            {
                var x = arraySnapshot != null ? arraySnapshot[i] : snapshot[i];
                if (Accepts(x, classFilter, selectedTypes, textFilter))
                {
                    local.Add(x!);
                }
            }

            chunkResults[chunk] = local;
        });

        var total = 0;
        foreach (var local in chunkResults)
        {
            total += local.Count;
        }

        var result = new List<AssetItem>(total);
        foreach (var local in chunkResults)
        {
            result.AddRange(local);
        }

        return result;
    }

    internal static List<AssetItem> Sort(IEnumerable<AssetItem>? assets, string? sortMember, bool descending)
    {
        var sorted = assets?
            .Where(static x => x != null)
            .ToList() ?? new List<AssetItem>();
        return SortInPlace(sorted, sortMember, descending);
    }

    /// <summary>Sorts a list that is already known to contain no null entries.</summary>
    internal static List<AssetItem> SortInPlace(List<AssetItem> sorted, string? sortMember, bool descending)
    {
        if (sorted.Count <= 1 || string.IsNullOrEmpty(sortMember))
        {
            return sorted;
        }

        var key = ResolveSortKey(sortMember);
        Comparison<AssetItem> comparison = (left, right) => Compare(left, right, key, descending);

        if (sorted.Count < ParallelSortThreshold)
        {
            sorted.Sort(comparison);
            return sorted;
        }

        var count = sorted.Count;
        var work = ArrayPool<AssetItem>.Shared.Rent(count);
        var scratch = ArrayPool<AssetItem>.Shared.Rent(count);
        try
        {
            var listSpan = CollectionsMarshal.AsSpan(sorted);
            listSpan.CopyTo(work);
            ParallelSortCore(work, scratch, count, comparison);
            work.AsSpan(0, count).CopyTo(listSpan);
        }
        finally
        {
            ArrayPool<AssetItem>.Shared.Return(work, clearArray: true);
            ArrayPool<AssetItem>.Shared.Return(scratch, clearArray: true);
        }

        return sorted;
    }

    internal static void ParallelSort(AssetItem[] items, Comparison<AssetItem> comparison)
    {
        var n = items.Length;
        var scratch = ArrayPool<AssetItem>.Shared.Rent(n);
        try
        {
            ParallelSortCore(items, scratch, n, comparison);
        }
        finally
        {
            ArrayPool<AssetItem>.Shared.Return(scratch, clearArray: true);
        }
    }

    private static void ParallelSortCore(AssetItem[] items, AssetItem[] scratch, int n, Comparison<AssetItem> comparison)
    {
        var parts = Math.Min(Environment.ProcessorCount, n / 4096);
        if (parts < 2)
        {
            Array.Sort(items, 0, n, Comparer<AssetItem>.Create(comparison));
            return;
        }

        var bounds = ArrayPool<int>.Shared.Rent(parts + 1);
        var nextRuns = ArrayPool<int>.Shared.Rent(((parts + 1) / 2) + 1);
        try
        {
            for (var i = 0; i <= parts; i++)
            {
                bounds[i] = (int)((long)n * i / parts);
            }

            Parallel.For(0, parts, i =>
            {
                new Span<AssetItem>(items, bounds[i], bounds[i + 1] - bounds[i]).Sort(comparison);
            });

            var src = items;
            var dst = scratch;
            var runs = bounds;
            var nextBuf = nextRuns;
            var runLen = parts + 1;
            while (runLen > 2)
            {
                var runCount = runLen - 1;
                var pairs = (runCount + 1) / 2;
                var from = src;
                var to = dst;
                var currentRuns = runs;
                Parallel.For(0, pairs, p =>
                {
                    var a = currentRuns[2 * p];
                    var b = currentRuns[Math.Min(2 * p + 1, runCount)];
                    var c = currentRuns[Math.Min(2 * p + 2, runCount)];
                    Merge(from, a, b, c, to, comparison);
                });

                for (var p = 0; p < pairs; p++)
                {
                    nextBuf[p] = currentRuns[2 * p];
                }

                nextBuf[pairs] = n;
                runLen = pairs + 1;
                (runs, nextBuf) = (nextBuf, runs);
                (src, dst) = (dst, src);
            }

            if (!ReferenceEquals(src, items))
            {
                Array.Copy(src, items, n);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(bounds);
            ArrayPool<int>.Shared.Return(nextRuns);
        }
    }

    private static void Merge(AssetItem[] source, int start, int mid, int end, AssetItem[] target, Comparison<AssetItem> comparison)
    {
        int i = start, j = mid, k = start;
        while (i < mid && j < end)
        {
            target[k++] = comparison(source[i], source[j]) <= 0 ? source[i++] : source[j++];
        }

        while (i < mid)
        {
            target[k++] = source[i++];
        }

        while (j < end)
        {
            target[k++] = source[j++];
        }
    }

    internal static SortKey ResolveSortKey(string? sortMember)
    {
        return sortMember switch
        {
            "PathID" => SortKey.PathID,
            "FullSize" or "Size" => SortKey.FullSize,
            "Container" => SortKey.Container,
            "DisplayType" or "Type" => SortKey.DisplayType,
            "Name" => SortKey.Name,
            _ => SortKey.None,
        };
    }

    internal static int Compare(AssetItem? left, AssetItem? right, SortKey key, bool descending)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }
        if (left == null)
        {
            return 1;
        }
        if (right == null)
        {
            return -1;
        }

        var result = key switch
        {
            SortKey.PathID => left.PathID.CompareTo(right.PathID),
            SortKey.FullSize => left.FullSize.CompareTo(right.FullSize),
            SortKey.Container => CompareNullableText(left.Container, right.Container),
            SortKey.DisplayType => CompareNullableText(left.DisplayType, right.DisplayType),
            SortKey.Name => CompareNullableText(left.Name, right.Name),
            _ => 0,
        };

        if (descending)
        {
            result = -result;
        }

        if (result != 0)
        {
            return result;
        }

        result = left.PathID.CompareTo(right.PathID);
        if (result != 0)
        {
            return result;
        }

        result = AssetItem.CompareUniqueId(left, right);
        if (result != 0)
        {
            return result;
        }

        return CompareNullableText(left.Name, right.Name);
    }

    internal static int CompareNullableText(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        var leftMissing = string.IsNullOrEmpty(left);
        var rightMissing = string.IsNullOrEmpty(right);
        if (leftMissing && rightMissing)
        {
            return 0;
        }
        if (leftMissing)
        {
            return 1;
        }
        if (rightMissing)
        {
            return -1;
        }

        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
