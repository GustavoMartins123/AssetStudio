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
using AssetStudio.Scheduling;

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
        File,
        Origin,
        ReferenceCount,
        ExportState,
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
        private readonly bool _canMatchPureAscii;
        private readonly bool _needleHasNoSeparator;
        private readonly bool _endsWithSeparator;
        private readonly TextFilter[]? _subTerms;
        private bool[]? _normalTypeSmallMatches;
        private bool[]? _fbxTypeSmallMatches;
        private HashSet<ClassIDType>? _normalSparseMatches;
        private HashSet<ClassIDType>? _fbxSparseMatches;
        private int _arenaTypeMasksReady;

        private TextFilter(string text, TextFilter[]? subTerms = null)
        {
            _text = text;
            _subTerms = subTerms;
            _endsWithSeparator = text.Length > 0 && text[^1] is '/' or '\\';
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
                _canMatchPureAscii = true;
                _needleHasNoSeparator = ((ReadOnlySpan<byte>)bytes).IndexOfAny((byte)'/', (byte)'\\') < 0;
            }
            else
            {
                _upperAsciiNeedle = Array.Empty<byte>();
                _isAsciiNeedle = false;
                _canMatchPureAscii = AssetIndexArena.CanNeedleMatchPureAscii(text.AsSpan());
                _needleHasNoSeparator = text.AsSpan().IndexOfAny('/', '\\') < 0;
            }
        }

        internal bool CanMatchPureAscii => _canMatchPureAscii;
        internal bool EndsWithSeparator => _endsWithSeparator;
        internal string Text => _text;
        internal bool IsAsciiNeedle => _isAsciiNeedle;
        internal byte[] UpperAsciiNeedle => _upperAsciiNeedle;
        internal TextFilter[]? SubTerms => _subTerms;

        internal void EnsureArenaTypeMasks()
        {
            if (Volatile.Read(ref _arenaTypeMasksReady) != 0)
            {
                return;
            }

            if (_canMatchPureAscii)
            {
                var normalSmall = new bool[SmallTypeCacheSize];
                var fbxSmall = new bool[SmallTypeCacheSize];
                HashSet<ClassIDType>? normalSparse = null;
                HashSet<ClassIDType>? fbxSparse = null;

                foreach (ClassIDType value in Enum.GetValues<ClassIDType>())
                {
                    var id = (int)value;
                    var normalHit = EvaluateNormalTypeMatch(value);
                    var fbxHit = EvaluateFbxTypeMatch(value);
                    if ((uint)id < SmallTypeCacheSize)
                    {
                        if (normalHit) normalSmall[id] = true;
                        if (fbxHit) fbxSmall[id] = true;
                    }
                    else
                    {
                        if (normalHit) (normalSparse ??= new HashSet<ClassIDType>()).Add(value);
                        if (fbxHit) (fbxSparse ??= new HashSet<ClassIDType>()).Add(value);
                    }
                }

                _normalSparseMatches = normalSparse;
                _fbxSparseMatches = fbxSparse;
                _normalTypeSmallMatches = normalSmall;
                _fbxTypeSmallMatches = fbxSmall;
            }

            if (_subTerms != null)
            {
                for (var i = 0; i < _subTerms.Length; i++)
                {
                    _subTerms[i].EnsureArenaTypeMasks();
                }
            }

            Volatile.Write(ref _arenaTypeMasksReady, 1);
        }

        private bool MatchesNormalTypeArena(ClassIDType type)
        {
            if (!_canMatchPureAscii)
            {
                return false;
            }

            if (Volatile.Read(ref _arenaTypeMasksReady) == 0)
            {
                return EvaluateNormalTypeMatch(type);
            }

            var id = (int)type;
            if ((uint)id < SmallTypeCacheSize)
            {
                return _normalTypeSmallMatches![id];
            }

            if (SparseDisplayTypes.ContainsKey(type))
            {
                return _normalSparseMatches != null && _normalSparseMatches.Contains(type);
            }

            return EvaluateNormalTypeMatch(type);
        }

        private bool MatchesFbxTypeArena(ClassIDType type)
        {
            if (!_canMatchPureAscii)
            {
                return false;
            }

            if (Volatile.Read(ref _arenaTypeMasksReady) == 0)
            {
                return EvaluateFbxTypeMatch(type);
            }

            var id = (int)type;
            if ((uint)id < SmallTypeCacheSize)
            {
                return _fbxTypeSmallMatches![id];
            }

            if (SparseDisplayTypes.ContainsKey(type))
            {
                return _fbxSparseMatches != null && _fbxSparseMatches.Contains(type);
            }

            return EvaluateFbxTypeMatch(type);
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

            if (!_canMatchPureAscii)
            {
                return false;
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
            return Matches(view, arenaIndex, type, rootDirMask: null, subTermDirMasks: null);
        }

        internal bool Matches(
            AssetIndexArena.ArenaReadView view,
            int arenaIndex,
            ClassIDType type,
            bool[]? rootDirMask,
            bool[]?[]? subTermDirMasks)
        {
            if (MatchesSingleNeedle(view, arenaIndex, type, rootDirMask))
            {
                return true;
            }

            if (_subTerms == null)
            {
                return false;
            }

            for (var i = 0; i < _subTerms.Length; i++)
            {
                var subMask = subTermDirMasks != null ? subTermDirMasks[i] : null;
                if (!_subTerms[i].MatchesSingleNeedle(view, arenaIndex, type, subMask))
                {
                    return false;
                }
            }

            return true;
        }

        private bool MatchesSingleNeedle(
            AssetIndexArena.ArenaReadView view,
            int arenaIndex,
            ClassIDType type,
            bool[]? dirMask)
        {
            if (MatchesNormalTypeArena(type))
            {
                return true;
            }

            ReadOnlySpan<byte> upperAsciiNeedle = _upperAsciiNeedle;
            ReadOnlySpan<char> charNeedle = _text.AsSpan();
            if (view.NameContainsOrdinalIgnoreCase(arenaIndex, upperAsciiNeedle, charNeedle, _isAsciiNeedle, _canMatchPureAscii))
            {
                return true;
            }

            if (dirMask != null)
            {
                var dirId = view.GetContainerDirId(arenaIndex);
                if ((uint)dirId < (uint)dirMask.Length)
                {
                    if (dirMask[dirId])
                    {
                        return true;
                    }

                    if (!_endsWithSeparator
                        && view.ContainerContainsOrdinalIgnoreCase(arenaIndex, dirMask, upperAsciiNeedle, charNeedle, _isAsciiNeedle, _canMatchPureAscii, _needleHasNoSeparator))
                    {
                        return true;
                    }
                }
                else if (view.ContainerContainsOrdinalIgnoreCase(arenaIndex, upperAsciiNeedle, charNeedle, _isAsciiNeedle, _canMatchPureAscii))
                {
                    return true;
                }
            }
            else if (view.ContainerContainsOrdinalIgnoreCase(arenaIndex, upperAsciiNeedle, charNeedle, _isAsciiNeedle, _canMatchPureAscii))
            {
                return true;
            }

            if (!_canMatchPureAscii)
            {
                return false;
            }

            if (view.ContainerContainsFbxSegment(arenaIndex) && MatchesFbxTypeArena(type))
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

    internal static bool CanNarrowFilterQuery(
        AssetClassItem? previousClassFilter,
        HashSet<ClassIDType>? previousSelectedTypes,
        string? previousFilter,
        AssetClassItem? nextClassFilter,
        HashSet<ClassIDType>? nextSelectedTypes,
        string? nextFilter)
    {
        if (previousClassFilter != null)
        {
            if (nextClassFilter == null
                || nextClassFilter.ClassID != previousClassFilter.ClassID
                || !string.Equals(nextClassFilter.UnityVersion ?? string.Empty, previousClassFilter.UnityVersion ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }
        }
        else if (nextClassFilter != null)
        {
            if (previousSelectedTypes != null && !previousSelectedTypes.Contains((ClassIDType)nextClassFilter.ClassID))
            {
                return false;
            }
        }
        else if (previousSelectedTypes != null)
        {
            if (nextSelectedTypes == null || !nextSelectedTypes.IsSubsetOf(previousSelectedTypes))
            {
                return false;
            }
        }

        var prev = previousFilter ?? string.Empty;
        var next = nextFilter ?? string.Empty;
        if (prev.Length == 0)
        {
            return true;
        }

        if (next.Length == 0)
        {
            return false;
        }

        if (string.Equals(prev, next, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prevTerms = GetEffectiveSearchTerms(prev);
        var nextTerms = GetEffectiveSearchTerms(next);

        if (prevTerms.Length == 1 && prevTerms[0].AsSpan().IndexOfAny(' ', '\t') >= 0 && nextTerms.Length > 1)
        {
            return false;
        }

        for (var i = 0; i < prevTerms.Length; i++)
        {
            var prevTerm = prevTerms[i];
            var covered = false;
            for (var j = 0; j < nextTerms.Length; j++)
            {
                if (nextTerms[j].Contains(prevTerm, StringComparison.OrdinalIgnoreCase))
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
            {
                return false;
            }
        }

        return true;
    }

    private static string[] GetEffectiveSearchTerms(string text)
    {
        if (text.AsSpan().IndexOfAny(' ', '\t') >= 0)
        {
            var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1)
            {
                return parts;
            }
        }

        return new[] { text };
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
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        string? filterText,
        CancellationToken token)
    {
        return FilterArena(arena, sourceIndices: null, sourceCount: 0, classFilter, selectedTypes, filterText, token);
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

        const int maxSpanSliceBuffer = 65_536;
        if (count <= maxSpanSliceBuffer)
        {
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

        var sliceBuffer = ArrayPool<int>.Shared.Rent(maxSpanSliceBuffer);
        try
        {
            textFilter?.EnsureArenaTypeMasks();
            var chunks = new List<int[]>();
            var totalMatches = 0;

            for (var offset = 0; offset < count; offset += maxSpanSliceBuffer)
            {
                token.ThrowIfCancellationRequested();
                var len = Math.Min(maxSpanSliceBuffer, count - offset);
                sourceIndices.Slice(offset, len).CopyTo(sliceBuffer);
                var sliceMatches = FilterArenaCore(arena, sliceBuffer, len, classFilter, selectedTypes, textFilter, token);
                if (sliceMatches.Length > 0)
                {
                    chunks.Add(sliceMatches);
                    totalMatches += sliceMatches.Length;
                }
            }

            if (totalMatches == 0)
            {
                return Array.Empty<int>();
            }

            if (chunks.Count == 1)
            {
                return chunks[0];
            }

            var combined = new int[totalMatches];
            var write = 0;
            for (var i = 0; i < chunks.Count; i++)
            {
                var part = chunks[i];
                Array.Copy(part, 0, combined, write, part.Length);
                write += part.Length;
            }

            return combined;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(sliceBuffer);
        }
    }

    internal static int[] FilterArena(
        AssetIndexArena arena,
        int[]? sourceIndices,
        int sourceCount,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        string? filterText,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(arena);
        var textFilter = TextFilter.Create(filterText);

        if (sourceIndices == null)
        {
            var arenaCount = arena.Count;
            if (arenaCount <= 0)
            {
                return Array.Empty<int>();
            }

            if (classFilter == null && selectedTypes != null && selectedTypes.Count == 0)
            {
                token.ThrowIfCancellationRequested();
                return Array.Empty<int>();
            }

            if (classFilter != null)
            {
                var classBucket = arena.GetIndicesForClassSnapshot((ClassIDType)classFilter.ClassID);
                if (classBucket.Length == 0)
                {
                    return Array.Empty<int>();
                }

                return FilterArenaCore(arena, classBucket, classBucket.Length, classFilter, selectedTypes: null, textFilter, token);
            }

            if (selectedTypes != null && selectedTypes.Count == 1)
            {
                ClassIDType onlyType = default;
                foreach (var t in selectedTypes)
                {
                    onlyType = t;
                }

                var classBucket = arena.GetIndicesForClassSnapshot(onlyType);
                if (classBucket.Length == 0)
                {
                    return Array.Empty<int>();
                }

                if (textFilter == null)
                {
                    token.ThrowIfCancellationRequested();
                    return classBucket;
                }

                return FilterArenaCore(arena, classBucket, classBucket.Length, classFilter: null, selectedTypes, textFilter, token);
            }

            if (selectedTypes != null && selectedTypes.Count > 1)
            {
                var combinedBucket = arena.GetIndicesForClassesSnapshot(selectedTypes);
                if (combinedBucket.Length == 0)
                {
                    return Array.Empty<int>();
                }

                if (textFilter == null)
                {
                    token.ThrowIfCancellationRequested();
                    return combinedBucket;
                }

                return FilterArenaCore(arena, combinedBucket, combinedBucket.Length, classFilter: null, selectedTypes, textFilter, token);
            }

            if (classFilter == null && selectedTypes == null && textFilter == null)
            {
                token.ThrowIfCancellationRequested();
                var identity = new int[arenaCount];
                for (var i = 0; i < arenaCount; i++)
                {
                    identity[i] = i;
                }

                return identity;
            }

            return FilterArenaCore(arena, sourceIndices: null, arenaCount, classFilter, selectedTypes, textFilter, token);
        }

        if (sourceCount <= 0)
        {
            return Array.Empty<int>();
        }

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
        int[]? sourceIndices,
        int sourceCount,
        AssetClassItem? classFilter,
        HashSet<ClassIDType>? selectedTypes,
        TextFilter? textFilter,
        CancellationToken token)
    {
        if (sourceCount <= 0)
        {
            return Array.Empty<int>();
        }

        bool[]? smallTypeMask = null;
        var hasSparseSelectedTypes = false;
        if (classFilter == null && selectedTypes != null)
        {
            if (selectedTypes.Count == 0)
            {
                return Array.Empty<int>();
            }

            smallTypeMask = new bool[SmallTypeCacheSize];
            foreach (var type in selectedTypes)
            {
                var id = (int)type;
                if ((uint)id < SmallTypeCacheSize)
                {
                    smallTypeMask[id] = true;
                }
                else
                {
                    hasSparseSelectedTypes = true;
                }
            }
        }

        textFilter?.EnsureArenaTypeMasks();

        var targetClassId = classFilter?.ClassID ?? 0;
        var targetUnityVersion = classFilter?.UnityVersion ?? string.Empty;
        var buildDirMasks = textFilter != null && sourceCount >= 256;

        return arena.ExecuteReadLocked(
            (SourceIndices: sourceIndices, SourceCount: sourceCount, HasClassFilter: classFilter != null, TargetClassId: targetClassId, TargetUnityVersion: targetUnityVersion, SelectedTypes: selectedTypes, SmallTypeMask: smallTypeMask, HasSparseSelectedTypes: hasSparseSelectedTypes, TextFilter: textFilter, BuildDirMasks: buildDirMasks, Token: token),
            static (view, state) =>
            {
                bool[]? originUnityMatch = null;
                var hasPerIndexOverrides = false;
                if (state.HasClassFilter)
                {
                    var originVersions = view.GetOriginSourceFileUnityVersionsSnapshot();
                    originUnityMatch = new bool[originVersions.Length];
                    for (var oid = 0; oid < originVersions.Length; oid++)
                    {
                        originUnityMatch[oid] = string.Equals(originVersions[oid], state.TargetUnityVersion, StringComparison.Ordinal);
                    }

                    hasPerIndexOverrides = view.HasPerIndexSourceFileOverrides;
                }

                bool[]? rootDirMask = null;
                bool[]?[]? subTermDirMasks = null;
                if (state.BuildDirMasks && state.TextFilter != null)
                {
                    rootDirMask = view.BuildContainerDirMatchMask(
                        state.TextFilter.UpperAsciiNeedle,
                        state.TextFilter.Text.AsSpan(),
                        state.TextFilter.IsAsciiNeedle,
                        state.TextFilter.CanMatchPureAscii,
                        out _);
                    var subTerms = state.TextFilter.SubTerms;
                    if (subTerms != null)
                    {
                        subTermDirMasks = new bool[]?[subTerms.Length];
                        for (var t = 0; t < subTerms.Length; t++)
                        {
                            var sub = subTerms[t];
                            subTermDirMasks[t] = view.BuildContainerDirMatchMask(
                                sub.UpperAsciiNeedle,
                                sub.Text.AsSpan(),
                                sub.IsAsciiNeedle,
                                sub.CanMatchPureAscii,
                                out _);
                        }
                    }
                }

                var count = state.SourceCount;
                var src = state.SourceIndices;

                bool MatchesRow(int idx)
                {
                    var type = view.GetType(idx);
                    if (state.HasClassFilter)
                    {
                        if ((int)type != state.TargetClassId)
                        {
                            return false;
                        }

                        if (hasPerIndexOverrides && view.TryGetPerIndexSourceFileOverride(idx, out var overrideFile))
                        {
                            if (!string.Equals(overrideFile?.unityVersion ?? string.Empty, state.TargetUnityVersion, StringComparison.Ordinal))
                            {
                                return false;
                            }
                        }
                        else
                        {
                            var oid = view.GetOriginId(idx);
                            if ((uint)oid >= (uint)originUnityMatch!.Length || !originUnityMatch[oid])
                            {
                                return false;
                            }
                        }
                    }
                    else if (state.SmallTypeMask != null)
                    {
                        var id = (int)type;
                        var allowed = (uint)id < SmallTypeCacheSize
                            ? state.SmallTypeMask[id]
                            : (state.HasSparseSelectedTypes && state.SelectedTypes!.Contains(type));
                        if (!allowed)
                        {
                            return false;
                        }
                    }

                    return state.TextFilter == null
                        || state.TextFilter.Matches(view, idx, type, rootDirMask, subTermDirMasks);
                }

                if (count < ParallelFilterThreshold)
                {
                    List<int>? matches = null;
                    for (var i = 0; i < count; i++)
                    {
                        if ((i & 4095) == 0)
                        {
                            state.Token.ThrowIfCancellationRequested();
                        }

                        var idx = src != null ? src[i] : i;
                        if (MatchesRow(idx))
                        {
                            (matches ??= new List<int>()).Add(idx);
                        }
                    }

                    return matches == null || matches.Count == 0 ? Array.Empty<int>() : matches.ToArray();
                }

                var requestedWorkers = Math.Max(1, Environment.ProcessorCount);
                var workerCount = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                    WorkloadKind.LatencySensitive,
                    WorkloadPriority.Interactive,
                    requestedWorkers);
                if (workerCount <= 1)
                {
                    List<int>? matches = null;
                    for (var i = 0; i < count; i++)
                    {
                        if ((i & 4095) == 0)
                        {
                            state.Token.ThrowIfCancellationRequested();
                        }

                        var idx = src != null ? src[i] : i;
                        if (MatchesRow(idx))
                        {
                            (matches ??= new List<int>()).Add(idx);
                        }
                    }

                    return matches == null || matches.Count == 0 ? Array.Empty<int>() : matches.ToArray();
                }

                var chunkSize = Math.Max(FilterChunkSize, (count + (workerCount * 4) - 1) / (workerCount * 4));
                var chunkCount = (count + chunkSize - 1) / chunkSize;
                var chunkResults = new List<int>?[chunkCount];
                var options = new ParallelOptions
                {
                    CancellationToken = state.Token,
                    MaxDegreeOfParallelism = workerCount,
                };

                Parallel.For(0, chunkCount, options, chunk =>
                {
                    var start = chunk * chunkSize;
                    var end = Math.Min(count, start + chunkSize);
                    List<int>? local = null;
                    for (var i = start; i < end; i++)
                    {
                        if (((i - start) & 4095) == 0)
                        {
                            state.Token.ThrowIfCancellationRequested();
                        }

                        var idx = src != null ? src[i] : i;
                        if (MatchesRow(idx))
                        {
                            (local ??= new List<int>()).Add(idx);
                        }
                    }

                    chunkResults[chunk] = local;
                });

                var total = 0;
                for (var c = 0; c < chunkCount; c++)
                {
                    var local = chunkResults[c];
                    if (local != null)
                    {
                        total += local.Count;
                    }
                }

                if (total == 0)
                {
                    return Array.Empty<int>();
                }

                var result = new int[total];
                var write = 0;
                for (var c = 0; c < chunkCount; c++)
                {
                    var local = chunkResults[c];
                    if (local != null && local.Count > 0)
                    {
                        local.CopyTo(result, write);
                        write += local.Count;
                    }
                }

                return result;
            });
    }

    internal static void SortArenaInPlace(AssetIndexArena arena, int[] indices, string? sortMember, bool descending)
    {
        SortArenaInPlace(arena, indices, indices?.Length ?? 0, sortMember, descending, referenceCountProvider: null, exportStateProvider: null);
    }

    internal static void SortArenaInPlace(
        AssetIndexArena arena,
        int[] indices,
        int count,
        string? sortMember,
        bool descending)
    {
        SortArenaInPlace(arena, indices, count, sortMember, descending, referenceCountProvider: null, exportStateProvider: null);
    }

    internal static void SortArenaInPlace(
        AssetIndexArena arena,
        int[] indices,
        int count,
        string? sortMember,
        bool descending,
        Func<int, int>? referenceCountProvider,
        Func<int, int>? exportStateProvider)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(indices);
        if (count <= 1 || string.IsNullOrEmpty(sortMember))
        {
            return;
        }

        var key = ResolveSortKey(sortMember);
        SortArenaInPlaceCore(arena, indices, count, key, descending, referenceCountProvider, exportStateProvider);
    }

    private static void SortArenaInPlaceCore(
        AssetIndexArena arena,
        int[] indices,
        int count,
        SortKey key,
        bool descending,
        Func<int, int>? referenceCountProvider = null,
        Func<int, int>? exportStateProvider = null)
    {
        var slots = ArrayPool<int>.Shared.Rent(count);
        var scratchSlots = ArrayPool<int>.Shared.Rent(count);
        var reordered = ArrayPool<int>.Shared.Rent(count);
        var pathIds = ArrayPool<long>.Shared.Rent(count);
        long[]? numericKeys = null;
        int[]? intKeys = null;
        int[]? bucketIds = null;
        int[]? containerDirIds = null;
        int[]? containerLeafIds = null;
        ulong[]? radixKeys64 = null;
        uint[]? radixKeys32 = null;

        try
        {
            for (var i = 0; i < count; i++)
            {
                slots[i] = i;
            }

            switch (key)
            {
                case SortKey.PathID:
                    arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds),
                        static (view, state) =>
                        {
                            for (var i = 0; i < state.Count; i++)
                            {
                                state.PathIds[i] = view.GetPathId(state.Indices[i]);
                            }
                        });

                    if (count < 256)
                    {
                        new Span<int>(slots, 0, count).Sort((l, r) =>
                        {
                            var cmp = pathIds[l].CompareTo(pathIds[r]);
                            if (descending) cmp = -cmp;
                            return cmp != 0 ? cmp : CompareArenaOrdinal(indices[l], indices[r]);
                        });
                    }
                    else
                    {
                        radixKeys64 = ArrayPool<ulong>.Shared.Rent(count);
                        for (var i = 0; i < count; i++)
                        {
                            var k = unchecked((ulong)pathIds[i]) ^ (1UL << 63);
                            radixKeys64[i] = descending ? ~k : k;
                        }

                        RadixSortSlotsByUInt64(slots, scratchSlots, radixKeys64, count);
                        SortEqualKeyTieRunsUInt64(slots, count, radixKeys64, indices, pathIds, comparePathIdFirst: false);
                    }
                    break;

                case SortKey.FullSize:
                    numericKeys = ArrayPool<long>.Shared.Rent(count);
                    arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds, Sizes: numericKeys),
                        static (view, state) =>
                        {
                            for (var i = 0; i < state.Count; i++)
                            {
                                var idx = state.Indices[i];
                                state.PathIds[i] = view.GetPathId(idx);
                                state.Sizes[i] = view.GetByteSize(idx);
                            }
                        });

                    if (count < 256)
                    {
                        var sizesRef = numericKeys;
                        new Span<int>(slots, 0, count).Sort((l, r) =>
                        {
                            var cmp = sizesRef[l].CompareTo(sizesRef[r]);
                            if (descending) cmp = -cmp;
                            return cmp != 0 ? cmp : ComparePathIdThenOrdinal(indices, pathIds, l, r);
                        });
                    }
                    else
                    {
                        radixKeys64 = ArrayPool<ulong>.Shared.Rent(count);
                        for (var i = 0; i < count; i++)
                        {
                            var k = unchecked((ulong)numericKeys[i]) ^ (1UL << 63);
                            radixKeys64[i] = descending ? ~k : k;
                        }

                        RadixSortSlotsByUInt64(slots, scratchSlots, radixKeys64, count);
                        SortEqualKeyTieRunsUInt64(slots, count, radixKeys64, indices, pathIds, comparePathIdFirst: true);
                    }
                    break;

                case SortKey.DisplayType:
                {
                    bucketIds = ArrayPool<int>.Shared.Rent(count);
                    var displayLabels = arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds, Buckets: bucketIds),
                        static (view, state) =>
                        {
                            var smallMap = new int[SmallTypeCacheSize * 2];
                            Array.Fill(smallMap, -1);
                            Dictionary<(int TypeId, bool IsFbx), int>? sparseMap = null;
                            var labels = new List<string>(32);

                            for (var i = 0; i < state.Count; i++)
                            {
                                var idx = state.Indices[i];
                                state.PathIds[i] = view.GetPathId(idx);
                                var type = view.GetType(idx);
                                var isFbx = view.ContainerContainsFbxSegment(idx);
                                var typeId = (int)type;

                                int bucket;
                                if ((uint)typeId < SmallTypeCacheSize)
                                {
                                    var mapIdx = (typeId << 1) | (isFbx ? 1 : 0);
                                    bucket = smallMap[mapIdx];
                                    if (bucket < 0)
                                    {
                                        bucket = labels.Count;
                                        smallMap[mapIdx] = bucket;
                                        labels.Add(GetCachedDisplayType(type, isFbx));
                                    }
                                }
                                else
                                {
                                    sparseMap ??= new Dictionary<(int, bool), int>();
                                    var keyTuple = (typeId, isFbx);
                                    if (!sparseMap.TryGetValue(keyTuple, out bucket))
                                    {
                                        bucket = labels.Count;
                                        sparseMap[keyTuple] = bucket;
                                        labels.Add(GetCachedDisplayType(type, isFbx));
                                    }
                                }

                                state.Buckets[i] = bucket;
                            }

                            return labels;
                        });

                    CountingSortByRankedLabels(slots, scratchSlots, bucketIds, count, displayLabels, descending, indices, pathIds);
                    break;
                }

                case SortKey.File:
                case SortKey.Origin:
                {
                    bucketIds = ArrayPool<int>.Shared.Rent(count);
                    var isOriginPath = key == SortKey.Origin;
                    var originLabels = arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds, Buckets: bucketIds, IsOriginPath: isOriginPath),
                        static (view, state) =>
                        {
                            var originCount = view.OriginCount;
                            var labels = new List<string>(originCount + 1);
                            for (var oid = 0; oid <= originCount; oid++)
                            {
                                var origin = view.GetOriginById(oid);
                                labels.Add(state.IsOriginPath ? origin.OriginalPath : origin.SerializedFileName);
                            }

                            for (var i = 0; i < state.Count; i++)
                            {
                                var idx = state.Indices[i];
                                state.PathIds[i] = view.GetPathId(idx);
                                state.Buckets[i] = view.GetOriginId(idx);
                            }

                            return labels;
                        });

                    CountingSortByRankedLabels(slots, scratchSlots, bucketIds, count, originLabels, descending, indices, pathIds);
                    break;
                }

                case SortKey.ReferenceCount:
                case SortKey.ExportState:
                {
                    arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds),
                        static (view, state) =>
                        {
                            for (var i = 0; i < state.Count; i++)
                            {
                                state.PathIds[i] = view.GetPathId(state.Indices[i]);
                            }
                        });

                    var provider = key == SortKey.ReferenceCount ? referenceCountProvider : exportStateProvider;
                    if (provider == null)
                    {
                        SortRangeByPathIdThenOrdinal(slots, 0, count, indices, pathIds);
                        break;
                    }

                    intKeys = ArrayPool<int>.Shared.Rent(count);
                    for (var i = 0; i < count; i++)
                    {
                        intKeys[i] = provider(indices[i]);
                    }

                    if (count < 256)
                    {
                        var valsRef = intKeys;
                        new Span<int>(slots, 0, count).Sort((l, r) =>
                        {
                            var cmp = valsRef[l].CompareTo(valsRef[r]);
                            if (descending) cmp = -cmp;
                            return cmp != 0 ? cmp : ComparePathIdThenOrdinal(indices, pathIds, l, r);
                        });
                    }
                    else
                    {
                        radixKeys32 = ArrayPool<uint>.Shared.Rent(count);
                        for (var i = 0; i < count; i++)
                        {
                            var k = unchecked((uint)intKeys[i]) ^ 0x8000_0000u;
                            radixKeys32[i] = descending ? ~k : k;
                        }

                        RadixSortSlotsByUInt32(slots, scratchSlots, radixKeys32, count);
                        SortEqualKeyTieRunsUInt32(slots, count, radixKeys32, indices, pathIds);
                    }
                    break;
                }

                case SortKey.Name:
                {
                    intKeys = ArrayPool<int>.Shared.Rent(count);
                    var nameRanks = arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds, NameIds: intKeys),
                        static (view, state) =>
                        {
                            for (var i = 0; i < state.Count; i++)
                            {
                                var idx = state.Indices[i];
                                state.PathIds[i] = view.GetPathId(idx);
                                state.NameIds[i] = view.GetNameId(idx);
                            }

                            return view.GetNameLexRanksSnapshot();
                        });

                    if (count < 256)
                    {
                        var idsRef = intKeys;
                        new Span<int>(slots, 0, count).Sort((l, r) =>
                        {
                            var cmp = nameRanks[idsRef[l]].CompareTo(nameRanks[idsRef[r]]);
                            if (descending) cmp = -cmp;
                            return cmp != 0 ? cmp : ComparePathIdThenOrdinal(indices, pathIds, l, r);
                        });
                    }
                    else
                    {
                        radixKeys32 = ArrayPool<uint>.Shared.Rent(count);
                        for (var i = 0; i < count; i++)
                        {
                            var k = unchecked((uint)nameRanks[intKeys[i]]);
                            radixKeys32[i] = descending ? ~k : k;
                        }

                        RadixSortSlotsByUInt32(slots, scratchSlots, radixKeys32, count);
                        SortEqualKeyTieRunsUInt32(slots, count, radixKeys32, indices, pathIds);
                    }
                    break;
                }

                case SortKey.Container:
                {
                    containerDirIds = ArrayPool<int>.Shared.Rent(count);
                    containerLeafIds = ArrayPool<int>.Shared.Rent(count);
                    radixKeys32 = ArrayPool<uint>.Shared.Rent(count);
                    var containerSnapshot = arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds, DirIds: containerDirIds, LeafIds: containerLeafIds, ContainerRanks: radixKeys32, Descending: descending),
                        static (view, state) =>
                        {
                            var anyRootOnlyLeaf = false;
                            for (var i = 0; i < state.Count; i++)
                            {
                                var idx = state.Indices[i];
                                state.PathIds[i] = view.GetPathId(idx);
                                var dirId = view.GetContainerDirId(idx);
                                var leafId = view.GetContainerLeafId(idx);
                                state.DirIds[i] = dirId;
                                state.LeafIds[i] = leafId;
                                if (dirId == 0 && leafId > 0)
                                {
                                    anyRootOnlyLeaf = true;
                                }
                            }

                            var (dirRanks, prefixRangeEnds, leafRanks) = view.GetContainerLexRanksSnapshot();
                            var anyOverlap = false;
                            for (var d = 1; d < dirRanks.Length; d++)
                            {
                                if (prefixRangeEnds[d] > dirRanks[d])
                                {
                                    anyOverlap = true;
                                    break;
                                }
                            }

                            var hasDenseRanks = false;
                            if (anyOverlap || anyRootOnlyLeaf)
                            {
                                var uniqueMap = new Dictionary<(int DirId, int LeafId), int>(256);
                                var uniquePairs = new List<(int DirId, int LeafId)>(256);
                                int lastDir = -1, lastLeaf = -1, lastId = -1;

                                for (var i = 0; i < state.Count; i++)
                                {
                                    var d = state.DirIds[i];
                                    var l = state.LeafIds[i];
                                    if (d == lastDir && l == lastLeaf)
                                    {
                                        state.ContainerRanks[i] = unchecked((uint)lastId);
                                        continue;
                                    }

                                    var pair = (d, l);
                                    if (!uniqueMap.TryGetValue(pair, out var id))
                                    {
                                        id = uniquePairs.Count;
                                        uniqueMap[pair] = id;
                                        uniquePairs.Add(pair);
                                    }

                                    lastDir = d;
                                    lastLeaf = l;
                                    lastId = id;
                                    state.ContainerRanks[i] = unchecked((uint)id);
                                }

                                int CompareUniquePair(int a, int b)
                                {
                                    var pa = uniquePairs[a];
                                    var pb = uniquePairs[b];
                                    if (pa.DirId == pb.DirId && pa.LeafId == pb.LeafId)
                                    {
                                        return 0;
                                    }
                                    if (pa.DirId == 0 && pa.LeafId == 0)
                                    {
                                        return 1;
                                    }
                                    if (pb.DirId == 0 && pb.LeafId == 0)
                                    {
                                        return -1;
                                    }
                                    if (pa.DirId > 0 && pb.DirId > 0)
                                    {
                                        var lr = dirRanks[pa.DirId];
                                        var rr = dirRanks[pb.DirId];
                                        if (lr == rr)
                                        {
                                            return leafRanks[pa.LeafId].CompareTo(leafRanks[pb.LeafId]);
                                        }
                                        if (lr < rr && rr > prefixRangeEnds[pa.DirId])
                                        {
                                            return -1;
                                        }
                                        if (lr > rr && lr > prefixRangeEnds[pb.DirId])
                                        {
                                            return 1;
                                        }
                                    }

                                    return view.CompareContainerIdsOrdinalIgnoreCase(pa.DirId, pa.LeafId, pb.DirId, pb.LeafId);
                                }

                                var order = new int[uniquePairs.Count];
                                for (var u = 0; u < order.Length; u++)
                                {
                                    order[u] = u;
                                }

                                Array.Sort(order, CompareUniquePair);

                                var denseRankById = new int[order.Length];
                                var currentRank = 0;
                                for (var u = 0; u < order.Length; u++)
                                {
                                    if (u > 0 && CompareUniquePair(order[u - 1], order[u]) != 0)
                                    {
                                        currentRank++;
                                    }

                                    denseRankById[order[u]] = currentRank;
                                }

                                for (var i = 0; i < state.Count; i++)
                                {
                                    var rank = unchecked((uint)denseRankById[(int)state.ContainerRanks[i]]);
                                    state.ContainerRanks[i] = state.Descending ? ~rank : rank;
                                }

                                hasDenseRanks = true;
                            }

                            return (DirRanks: dirRanks, LeafRanks: leafRanks, HasDenseRanks: hasDenseRanks);
                        });

                    if (containerSnapshot.HasDenseRanks)
                    {
                        if (count < 256)
                        {
                            var ranksRef = radixKeys32;
                            new Span<int>(slots, 0, count).Sort((l, r) =>
                            {
                                var cmp = ranksRef[l].CompareTo(ranksRef[r]);
                                return cmp != 0 ? cmp : ComparePathIdThenOrdinal(indices, pathIds, l, r);
                            });
                        }
                        else
                        {
                            RadixSortSlotsByUInt32(slots, scratchSlots, radixKeys32, count);
                            SortEqualKeyTieRunsUInt32(slots, count, radixKeys32, indices, pathIds);
                        }
                    }
                    else
                    {
                        var dirRanks = containerSnapshot.DirRanks;
                        var leafRanks = containerSnapshot.LeafRanks;
                        if (count < 256)
                        {
                            var dirsRef = containerDirIds;
                            var leavesRef = containerLeafIds;
                            new Span<int>(slots, 0, count).Sort((l, r) =>
                            {
                                var ld = dirsRef[l];
                                var ll = leavesRef[l];
                                var rd = dirsRef[r];
                                var rl = leavesRef[r];
                                var lKey = ld == 0 && ll == 0 ? ulong.MaxValue : (((ulong)unchecked((uint)dirRanks[ld]) << 32) | unchecked((uint)(leafRanks[ll] + 1)));
                                var rKey = rd == 0 && rl == 0 ? ulong.MaxValue : (((ulong)unchecked((uint)dirRanks[rd]) << 32) | unchecked((uint)(leafRanks[rl] + 1)));
                                var cmp = lKey.CompareTo(rKey);
                                if (descending) cmp = -cmp;
                                return cmp != 0 ? cmp : ComparePathIdThenOrdinal(indices, pathIds, l, r);
                            });
                        }
                        else
                        {
                            radixKeys64 = ArrayPool<ulong>.Shared.Rent(count);
                            for (var i = 0; i < count; i++)
                            {
                                var d = containerDirIds[i];
                                var l = containerLeafIds[i];
                                var k = d == 0 && l == 0
                                    ? ulong.MaxValue
                                    : (((ulong)unchecked((uint)dirRanks[d]) << 32) | unchecked((uint)(leafRanks[l] + 1)));
                                radixKeys64[i] = descending ? ~k : k;
                            }

                            RadixSortSlotsByUInt64(slots, scratchSlots, radixKeys64, count);
                            SortEqualKeyTieRunsUInt64(slots, count, radixKeys64, indices, pathIds, comparePathIdFirst: true);
                        }
                    }
                    break;
                }

                default:
                    arena.ExecuteReadLocked(
                        (Indices: indices, Count: count, PathIds: pathIds),
                        static (view, state) =>
                        {
                            for (var i = 0; i < state.Count; i++)
                            {
                                state.PathIds[i] = view.GetPathId(state.Indices[i]);
                            }
                        });
                    SortRangeByPathIdThenOrdinal(slots, 0, count, indices, pathIds);
                    break;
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
            if (numericKeys != null) ArrayPool<long>.Shared.Return(numericKeys);
            if (intKeys != null) ArrayPool<int>.Shared.Return(intKeys);
            if (bucketIds != null) ArrayPool<int>.Shared.Return(bucketIds);
            if (containerDirIds != null) ArrayPool<int>.Shared.Return(containerDirIds);
            if (containerLeafIds != null) ArrayPool<int>.Shared.Return(containerLeafIds);
            if (radixKeys64 != null) ArrayPool<ulong>.Shared.Return(radixKeys64);
            if (radixKeys32 != null) ArrayPool<uint>.Shared.Return(radixKeys32);
        }
    }

    private static void CountingSortByRankedLabels(
        int[] slots,
        int[] scratchSlots,
        int[] bucketIds,
        int count,
        List<string> labels,
        bool descending,
        int[] indices,
        long[] pathIds)
    {
        var labelCount = labels.Count;
        if (labelCount == 0)
        {
            return;
        }

        var order = new int[labelCount];
        for (var i = 0; i < labelCount; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) =>
        {
            var cmp = CompareNullableText(labels[a], labels[b]);
            if (descending) cmp = -cmp;
            return cmp;
        });

        var rankByBucket = new int[labelCount];
        var denseRank = 0;
        for (var i = 0; i < labelCount; i++)
        {
            if (i > 0)
            {
                var cmp = CompareNullableText(labels[order[i - 1]], labels[order[i]]);
                if (cmp != 0)
                {
                    denseRank++;
                }
            }

            rankByBucket[order[i]] = denseRank;
        }

        var rankCount = denseRank + 1;
        if (rankCount == 1)
        {
            SortRangeByPathIdThenOrdinal(slots, 0, count, indices, pathIds);
            return;
        }

        var counts = new int[rankCount];
        for (var i = 0; i < count; i++)
        {
            counts[rankByBucket[bucketIds[i]]]++;
        }

        var offsets = new int[rankCount];
        var starts = new int[rankCount];
        var sum = 0;
        for (var r = 0; r < rankCount; r++)
        {
            starts[r] = sum;
            offsets[r] = sum;
            sum += counts[r];
        }

        for (var i = 0; i < count; i++)
        {
            var r = rankByBucket[bucketIds[i]];
            scratchSlots[offsets[r]++] = i;
        }

        Array.Copy(scratchSlots, 0, slots, 0, count);

        var sortDop = rankCount > 1 && count >= ParallelSortThreshold
            ? GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.LatencySensitive,
                WorkloadPriority.Interactive,
                Math.Min(Environment.ProcessorCount, rankCount))
            : 1;
        if (sortDop > 1)
        {
            Parallel.For(0, rankCount, new ParallelOptions { MaxDegreeOfParallelism = sortDop }, r =>
            {
                if (counts[r] > 1)
                {
                    SortRangeByPathIdThenOrdinal(slots, starts[r], counts[r], indices, pathIds);
                }
            });
        }
        else
        {
            for (var r = 0; r < rankCount; r++)
            {
                if (counts[r] > 1)
                {
                    SortRangeByPathIdThenOrdinal(slots, starts[r], counts[r], indices, pathIds);
                }
            }
        }
    }

    private static void RadixSortSlotsByUInt64(int[] slots, int[] scratch, ulong[] keys, int count)
    {
        Span<int> hist = stackalloc int[8 * 256];
        hist.Clear();

        for (var i = 0; i < count; i++)
        {
            var k = keys[i];
            hist[(int)(k & 0xFF)]++;
            hist[256 + (int)((k >> 8) & 0xFF)]++;
            hist[512 + (int)((k >> 16) & 0xFF)]++;
            hist[768 + (int)((k >> 24) & 0xFF)]++;
            hist[1024 + (int)((k >> 32) & 0xFF)]++;
            hist[1280 + (int)((k >> 40) & 0xFF)]++;
            hist[1536 + (int)((k >> 48) & 0xFF)]++;
            hist[1792 + (int)((k >> 56) & 0xFF)]++;
        }

        var src = slots;
        var dst = scratch;
        Span<int> offsets = stackalloc int[256];

        for (var pass = 0; pass < 8; pass++)
        {
            var shift = pass * 8;
            var firstBucket = (int)((keys[src[0]] >> shift) & 0xFF);
            var h = hist.Slice(pass * 256, 256);
            if (h[firstBucket] == count)
            {
                continue;
            }

            var sum = 0;
            for (var b = 0; b < 256; b++)
            {
                offsets[b] = sum;
                sum += h[b];
            }

            for (var i = 0; i < count; i++)
            {
                var s = src[i];
                var bucket = (int)((keys[s] >> shift) & 0xFF);
                dst[offsets[bucket]++] = s;
            }

            (src, dst) = (dst, src);
        }

        if (!ReferenceEquals(src, slots))
        {
            Array.Copy(src, 0, slots, 0, count);
        }
    }

    private static void RadixSortSlotsByUInt32(int[] slots, int[] scratch, uint[] keys, int count)
    {
        Span<int> hist = stackalloc int[4 * 256];
        hist.Clear();

        for (var i = 0; i < count; i++)
        {
            var k = keys[i];
            hist[(int)(k & 0xFF)]++;
            hist[256 + (int)((k >> 8) & 0xFF)]++;
            hist[512 + (int)((k >> 16) & 0xFF)]++;
            hist[768 + (int)((k >> 24) & 0xFF)]++;
        }

        var src = slots;
        var dst = scratch;
        Span<int> offsets = stackalloc int[256];

        for (var pass = 0; pass < 4; pass++)
        {
            var shift = pass * 8;
            var firstBucket = (int)((keys[src[0]] >> shift) & 0xFF);
            var h = hist.Slice(pass * 256, 256);
            if (h[firstBucket] == count)
            {
                continue;
            }

            var sum = 0;
            for (var b = 0; b < 256; b++)
            {
                offsets[b] = sum;
                sum += h[b];
            }

            for (var i = 0; i < count; i++)
            {
                var s = src[i];
                var bucket = (int)((keys[s] >> shift) & 0xFF);
                dst[offsets[bucket]++] = s;
            }

            (src, dst) = (dst, src);
        }

        if (!ReferenceEquals(src, slots))
        {
            Array.Copy(src, 0, slots, 0, count);
        }
    }

    private static void SortEqualKeyTieRunsUInt64(
        int[] slots,
        int count,
        ulong[] keys,
        int[] indices,
        long[] pathIds,
        bool comparePathIdFirst)
    {
        var start = 0;
        while (start < count)
        {
            var key = keys[slots[start]];
            var end = start + 1;
            while (end < count && keys[slots[end]] == key)
            {
                end++;
            }

            var len = end - start;
            if (len > 1)
            {
                if (comparePathIdFirst)
                {
                    SortRangeByPathIdThenOrdinal(slots, start, len, indices, pathIds);
                }
                else
                {
                    SortRangeByOrdinal(slots, start, len, indices);
                }
            }

            start = end;
        }
    }

    private static void SortEqualKeyTieRunsUInt32(
        int[] slots,
        int count,
        uint[] keys,
        int[] indices,
        long[] pathIds)
    {
        var start = 0;
        while (start < count)
        {
            var key = keys[slots[start]];
            var end = start + 1;
            while (end < count && keys[slots[end]] == key)
            {
                end++;
            }

            var len = end - start;
            if (len > 1)
            {
                SortRangeByPathIdThenOrdinal(slots, start, len, indices, pathIds);
            }

            start = end;
        }
    }

    private static void SortRangeByPathIdThenOrdinal(int[] slots, int start, int length, int[] indices, long[] pathIds)
    {
        if (length <= 1)
        {
            return;
        }

        if (length < 256)
        {
            new Span<int>(slots, start, length).Sort((l, r) => ComparePathIdThenOrdinal(indices, pathIds, l, r));
            return;
        }

        var localSlots = ArrayPool<int>.Shared.Rent(length);
        var localScratch = ArrayPool<int>.Shared.Rent(length);
        var localKeys = ArrayPool<ulong>.Shared.Rent(length);
        try
        {
            for (var i = 0; i < length; i++)
            {
                localSlots[i] = i;
                localKeys[i] = unchecked((ulong)pathIds[slots[start + i]]) ^ (1UL << 63);
            }

            RadixSortSlotsByUInt64(localSlots, localScratch, localKeys, length);

            var temp = ArrayPool<int>.Shared.Rent(length);
            try
            {
                for (var i = 0; i < length; i++)
                {
                    temp[i] = slots[start + localSlots[i]];
                }

                Array.Copy(temp, 0, slots, start, length);
            }
            finally
            {
                ArrayPool<int>.Shared.Return(temp);
            }

            var runStart = 0;
            while (runStart < length)
            {
                var p = pathIds[slots[start + runStart]];
                var runEnd = runStart + 1;
                while (runEnd < length && pathIds[slots[start + runEnd]] == p)
                {
                    runEnd++;
                }

                if (runEnd - runStart > 1)
                {
                    SortRangeByOrdinal(slots, start + runStart, runEnd - runStart, indices);
                }

                runStart = runEnd;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(localSlots);
            ArrayPool<int>.Shared.Return(localScratch);
            ArrayPool<ulong>.Shared.Return(localKeys);
        }
    }

    private static void SortRangeByOrdinal(int[] slots, int start, int length, int[] indices)
    {
        if (length <= 1)
        {
            return;
        }

        new Span<int>(slots, start, length).Sort((l, r) => CompareArenaOrdinal(indices[l], indices[r]));
    }

    private static int ComparePathIdThenOrdinal(int[] indices, long[] pathIds, int l, int r)
    {
        var cmp = pathIds[l].CompareTo(pathIds[r]);
        return cmp != 0 ? cmp : CompareArenaOrdinal(indices[l], indices[r]);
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
        return MergeSortedArenaBatch(arena, sortedExisting, existingCount, incomingUnsorted, incomingCount, sortMember, descending, referenceCountProvider: null, exportStateProvider: null);
    }

    internal static int[] MergeSortedArenaBatch(
        AssetIndexArena arena,
        int[] sortedExisting,
        int existingCount,
        int[] incomingUnsorted,
        int incomingCount,
        string? sortMember,
        bool descending,
        Func<int, int>? referenceCountProvider,
        Func<int, int>? exportStateProvider)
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
        if (existingCount == 0)
        {
            if (incomingCount == 1)
            {
                return new[] { incomingUnsorted[0] };
            }

            var exact = new int[incomingCount];
            Array.Copy(incomingUnsorted, exact, incomingCount);
            SortArenaInPlaceCore(arena, exact, incomingCount, key, descending, referenceCountProvider, exportStateProvider);
            return exact;
        }

        int[]? rentedIncoming = null;
        var incomingData = incomingUnsorted;
        try
        {
            if (incomingCount > 1)
            {
                rentedIncoming = ArrayPool<int>.Shared.Rent(incomingCount);
                Array.Copy(incomingUnsorted, rentedIncoming, incomingCount);
                SortArenaInPlaceCore(arena, rentedIncoming, incomingCount, key, descending, referenceCountProvider, exportStateProvider);
                incomingData = rentedIncoming;
            }

            var merged = new int[totalCount];
            arena.ExecuteReadLocked(
                (SortedExisting: sortedExisting, ExistingCount: existingCount, IncomingCopy: incomingData, IncomingCount: incomingCount, Merged: merged, Key: key, Descending: descending, RefProvider: referenceCountProvider, StateProvider: exportStateProvider),
                static (view, state) =>
                {
                    var incomingPathIds = ArrayPool<long>.Shared.Rent(state.IncomingCount);
                    long[]? incomingNums = null;
                    int[]? incomingNameIds = null;
                    int[]? incomingDirIds = null;
                    int[]? incomingLeafIds = null;
                    int[]? incomingMetricInts = null;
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
                        else if (state.Key is SortKey.File or SortKey.Origin)
                        {
                            var isOriginPath = state.Key == SortKey.Origin;
                            incomingTexts = ArrayPool<string>.Shared.Rent(state.IncomingCount);
                            for (var j = 0; j < state.IncomingCount; j++)
                            {
                                var origin = view.GetOrigin(state.IncomingCopy[j]);
                                incomingTexts[j] = isOriginPath ? origin.OriginalPath : origin.SerializedFileName;
                            }
                        }
                        else if (state.Key is SortKey.ReferenceCount or SortKey.ExportState)
                        {
                            var provider = state.Key == SortKey.ReferenceCount ? state.RefProvider : state.StateProvider;
                            incomingMetricInts = ArrayPool<int>.Shared.Rent(state.IncomingCount);
                            for (var j = 0; j < state.IncomingCount; j++)
                            {
                                incomingMetricInts[j] = provider != null ? provider(state.IncomingCopy[j]) : 0;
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
                            incomingMetricInts != null ? incomingMetricInts[0] : 0,
                            incomingTexts != null ? incomingTexts[0] : null,
                            state.Key,
                            state.Descending,
                            state.RefProvider,
                            state.StateProvider) <= 0)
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
                            var incMetric = incomingMetricInts != null ? incomingMetricInts[ij] : 0;
                            var incText = incomingTexts != null ? incomingTexts[ij] : null;

                            if (ei >= state.ExistingCount)
                            {
                                var remIncoming = state.IncomingCount - ij;
                                Array.Copy(state.IncomingCopy, ij, state.Merged, w, remIncoming);
                                w += remIncoming;
                                break;
                            }

                            if (CompareExistingToIncoming(view, state.SortedExisting[ei], incIdx, incPathId, incNum, incNameId, incDirId, incLeafId, incMetric, incText, state.Key, state.Descending, state.RefProvider, state.StateProvider) <= 0)
                            {
                                var maxOffset = state.ExistingCount - ei;
                                var prevOffset = 0;
                                var offset = 1;
                                while (offset < maxOffset)
                                {
                                    if (CompareExistingToIncoming(view, state.SortedExisting[ei + offset], incIdx, incPathId, incNum, incNameId, incDirId, incLeafId, incMetric, incText, state.Key, state.Descending, state.RefProvider, state.StateProvider) > 0)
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
                                    if (CompareExistingToIncoming(view, state.SortedExisting[mid], incIdx, incPathId, incNum, incNameId, incDirId, incLeafId, incMetric, incText, state.Key, state.Descending, state.RefProvider, state.StateProvider) > 0)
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
                        if (incomingMetricInts != null) ArrayPool<int>.Shared.Return(incomingMetricInts);
                        if (incomingTexts != null) ArrayPool<string>.Shared.Return(incomingTexts, clearArray: true);
                    }
                });

            return merged;
        }
        finally
        {
            if (rentedIncoming != null)
            {
                ArrayPool<int>.Shared.Return(rentedIncoming);
            }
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
        int incomingMetric,
        string? incomingText,
        SortKey key,
        bool descending,
        Func<int, int>? referenceCountProvider,
        Func<int, int>? exportStateProvider)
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

            case SortKey.File:
                cmp = CompareNullableText(view.GetOrigin(existingIdx).SerializedFileName, incomingText);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);

            case SortKey.Origin:
                cmp = CompareNullableText(view.GetOrigin(existingIdx).OriginalPath, incomingText);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);

            case SortKey.ReferenceCount:
                cmp = (referenceCountProvider != null ? referenceCountProvider(existingIdx) : 0).CompareTo(incomingMetric);
                if (descending) cmp = -cmp;
                if (cmp != 0) return cmp;
                existingPathId = view.GetPathId(existingIdx);
                return CompareArenaTieBreak(view, existingIdx, incomingIdx, existingPathId, incomingPathId);

            case SortKey.ExportState:
                cmp = (exportStateProvider != null ? exportStateProvider(existingIdx) : 0).CompareTo(incomingMetric);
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
        var requestedParts = Math.Min(Environment.ProcessorCount, n / 4096);
        var parts = requestedParts >= 2
            ? GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.LatencySensitive,
                WorkloadPriority.Interactive,
                requestedParts)
            : 1;
        if (parts < 2)
        {
            new Span<int>(items, 0, n).Sort(comparison);
            return;
        }

        var bounds = ArrayPool<int>.Shared.Rent(parts + 1);
        var nextRuns = ArrayPool<int>.Shared.Rent(((parts + 1) / 2) + 1);
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = parts };
        try
        {
            for (var i = 0; i <= parts; i++)
            {
                bounds[i] = (int)((long)n * i / parts);
            }

            Parallel.For(0, parts, parallelOptions, i =>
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
                if (pairs <= 1)
                {
                    var a = currentRuns[0];
                    var b = currentRuns[Math.Min(1, runCount)];
                    var c = currentRuns[Math.Min(2, runCount)];
                    MergeInts(from, a, b, c, to, comparison);
                }
                else
                {
                    Parallel.For(0, pairs, parallelOptions, p =>
                    {
                        var a = currentRuns[2 * p];
                        var b = currentRuns[Math.Min(2 * p + 1, runCount)];
                        var c = currentRuns[Math.Min(2 * p + 2, runCount)];
                        MergeInts(from, a, b, c, to, comparison);
                    });
                }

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

        var filterDop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.LatencySensitive,
            WorkloadPriority.Interactive,
            Math.Max(1, Environment.ProcessorCount - 1));
        if (filterDop <= 1)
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
            MaxDegreeOfParallelism = filterDop,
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
        var requestedParts = Math.Min(Environment.ProcessorCount, n / 4096);
        var parts = requestedParts >= 2
            ? GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.LatencySensitive,
                WorkloadPriority.Interactive,
                requestedParts)
            : 1;
        if (parts < 2)
        {
            Array.Sort(items, 0, n, Comparer<AssetItem>.Create(comparison));
            return;
        }

        var bounds = ArrayPool<int>.Shared.Rent(parts + 1);
        var nextRuns = ArrayPool<int>.Shared.Rent(((parts + 1) / 2) + 1);
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = parts };
        try
        {
            for (var i = 0; i <= parts; i++)
            {
                bounds[i] = (int)((long)n * i / parts);
            }

            Parallel.For(0, parts, parallelOptions, i =>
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
                if (pairs <= 1)
                {
                    var a = currentRuns[0];
                    var b = currentRuns[Math.Min(1, runCount)];
                    var c = currentRuns[Math.Min(2, runCount)];
                    Merge(from, a, b, c, to, comparison);
                }
                else
                {
                    Parallel.For(0, pairs, parallelOptions, p =>
                    {
                        var a = currentRuns[2 * p];
                        var b = currentRuns[Math.Min(2 * p + 1, runCount)];
                        var c = currentRuns[Math.Min(2 * p + 2, runCount)];
                        Merge(from, a, b, c, to, comparison);
                    });
                }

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
            "File" or "SourceFile" or "SerializedFileName" => SortKey.File,
            "Origin" or "OriginalPath" => SortKey.Origin,
            "ReferenceCount" or "References" => SortKey.ReferenceCount,
            "ExportState" or "Status" => SortKey.ExportState,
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
            SortKey.File => CompareNullableText(
                left.SourceFile?.fileName ?? left.Handle?.SerializedFileName,
                right.SourceFile?.fileName ?? right.Handle?.SerializedFileName),
            SortKey.Origin => CompareNullableText(
                left.SourceFile?.originalPath ?? left.Handle?.OriginalPath,
                right.SourceFile?.originalPath ?? right.Handle?.OriginalPath),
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

        result = CompareNullableText(left.Name, right.Name);
        if (result != 0)
        {
            return result;
        }

        result = ((int)left.Type).CompareTo((int)right.Type);
        if (result != 0)
        {
            return result;
        }

        result = CompareNullableText(left.Container, right.Container);
        if (result != 0)
        {
            return result;
        }

        return left.FullSize.CompareTo(right.FullSize);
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
