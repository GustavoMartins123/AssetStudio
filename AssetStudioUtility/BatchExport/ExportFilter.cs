using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;

namespace AssetStudio.BatchExport
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExportMatchKind
    {
        Substring,
        Glob,
        Regex,
        Exact
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DependencySelectionDirection
    {
        None,
        Forward,
        Reverse,
        Both
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PropertyPredicateOperator
    {
        Exists,
        NotExists,
        Equals,
        NotEquals,
        Contains,
        GreaterThan,
        GreaterThanOrEqual,
        LessThan,
        LessThanOrEqual,
        Regex
    }

    /// <summary>
    /// Stable file-scoped asset identity independent of analysis project references.
    /// </summary>
    public readonly record struct BatchAssetKey : IComparable<BatchAssetKey>
    {
        private static readonly StringComparison ScopeComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static readonly StringComparer ScopeComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        public string FileScopeKey { get; }
        public long PathId { get; }

        public BatchAssetKey(string fileScopeKey, long pathId)
        {
            FileScopeKey = NormalizeScope(fileScopeKey);
            PathId = pathId;
        }

        public string FormattedKey => string.Create(CultureInfo.InvariantCulture, $"{FileScopeKey}#{PathId}");

        public bool Equals(BatchAssetKey other) =>
            PathId == other.PathId
            && string.Equals(FileScopeKey, other.FileScopeKey, ScopeComparison);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(FileScopeKey, ScopeComparer);
            hash.Add(PathId);
            return hash.ToHashCode();
        }

        public int CompareTo(BatchAssetKey other)
        {
            int cmp = string.Compare(FileScopeKey, other.FileScopeKey, ScopeComparison);
            return cmp != 0 ? cmp : PathId.CompareTo(other.PathId);
        }

        public override string ToString() => FormattedKey;

        public static string NormalizeScope(string? scope)
        {
            if (string.IsNullOrWhiteSpace(scope))
            {
                return "unknown";
            }

            return scope.Trim().Replace('\\', '/');
        }

        public static BatchAssetKey FromHandle(AssetHandle handle, Func<SerializedFile, string>? scopeKeyResolver = null)
        {
            ArgumentNullException.ThrowIfNull(handle);
            if (handle.SourceFile != null && scopeKeyResolver != null)
            {
                return new BatchAssetKey(scopeKeyResolver(handle.SourceFile), handle.PathID);
            }

            string scope = !string.IsNullOrWhiteSpace(handle.SerializedFileName)
                ? handle.SerializedFileName
                : (!string.IsNullOrWhiteSpace(handle.OriginalPath) ? handle.OriginalPath : "unknown");
            return new BatchAssetKey(scope, handle.PathID);
        }
    }

    /// <summary>
    /// Abstraction over AssetDependencyGraph (or any custom dependency provider) so core batch export
    /// stays decoupled from AssetStudio.Analysis while CLI/GUI/tests plug in the full dependency graph.
    /// </summary>
    public interface IBatchDependencyResolver
    {
        BatchAssetKey GetAssetKey(AssetHandle handle);

        IReadOnlyCollection<BatchAssetKey> GetDependencies(
            BatchAssetKey seed,
            bool transitive,
            int maxDepth,
            bool includeHeuristics);

        IReadOnlyCollection<BatchAssetKey> GetConsumers(
            BatchAssetKey seed,
            bool transitive,
            int maxDepth,
            bool includeHeuristics);
    }

    public sealed class ExportStringMatcher
    {
        public string Pattern { get; set; } = string.Empty;
        public ExportMatchKind MatchKind { get; set; } = ExportMatchKind.Substring;
        public bool CaseSensitive { get; set; }

        public ExportStringMatcher Clone() => new()
        {
            Pattern = Pattern,
            MatchKind = MatchKind,
            CaseSensitive = CaseSensitive
        };

        public bool IsMatch(string? input)
        {
            if (string.IsNullOrEmpty(Pattern))
            {
                return true;
            }

            string candidate = input ?? string.Empty;
            StringComparison comparison = CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

            switch (MatchKind)
            {
                case ExportMatchKind.Exact:
                    return string.Equals(candidate, Pattern, comparison);
                case ExportMatchKind.Substring:
                    return candidate.Contains(Pattern, comparison);
                case ExportMatchKind.Glob:
                    return IsGlobMatch(candidate.AsSpan(), Pattern.AsSpan(), CaseSensitive);
                case ExportMatchKind.Regex:
                    return ExportFilterEvaluator.IsSafeRegexMatch(candidate, Pattern, CaseSensitive, "ExportStringMatcher");
                default:
                    return false;
            }
        }

        public void Validate(List<string> errors, string context)
        {
            if (MatchKind == ExportMatchKind.Regex && !string.IsNullOrEmpty(Pattern))
            {
                try
                {
                    _ = ExportFilterEvaluator.GetOrCreateSafeRegex(Pattern, CaseSensitive);
                }
                catch (ArgumentException ex)
                {
                    errors.Add($"Invalid regex pattern in {context} ('{Pattern}'): {ex.Message}");
                }
            }
        }

        internal static bool IsGlobMatch(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern, bool caseSensitive)
        {
            int ti = 0;
            int pi = 0;
            int starPi = -1;
            int starTi = 0;

            while (ti < input.Length)
            {
                if (pi < pattern.Length && (pattern[pi] == '?' || CharsEqual(input[ti], pattern[pi], caseSensitive)))
                {
                    ti++;
                    pi++;
                }
                else if (pi < pattern.Length && pattern[pi] == '*')
                {
                    starPi = pi++;
                    starTi = ti;
                }
                else if (starPi >= 0)
                {
                    pi = starPi + 1;
                    ti = ++starTi;
                }
                else
                {
                    return false;
                }
            }

            while (pi < pattern.Length && pattern[pi] == '*')
            {
                pi++;
            }

            return pi == pattern.Length;
        }

        private static bool CharsEqual(char a, char b, bool caseSensitive)
        {
            if (a == b)
            {
                return true;
            }

            if (caseSensitive)
            {
                return false;
            }

            return char.ToUpperInvariant(a) == char.ToUpperInvariant(b)
                || char.ToLowerInvariant(a) == char.ToLowerInvariant(b);
        }
    }

    public sealed class ExportDependencyFilterSpec
    {
        public DependencySelectionDirection Direction { get; set; } = DependencySelectionDirection.None;
        public bool Transitive { get; set; } = true;
        public int MaxDepth { get; set; } = 64;
        public bool IncludeSeeds { get; set; } = true;
        public bool IncludeHeuristics { get; set; }
        public bool ApplyTypeFilterAfterDependencies { get; set; }

        public ExportDependencyFilterSpec Clone() => new()
        {
            Direction = Direction,
            Transitive = Transitive,
            MaxDepth = MaxDepth,
            IncludeSeeds = IncludeSeeds,
            IncludeHeuristics = IncludeHeuristics,
            ApplyTypeFilterAfterDependencies = ApplyTypeFilterAfterDependencies
        };
    }

    public sealed class ExportPropertyPredicate
    {
        public string PropertyPath { get; set; } = string.Empty;
        public PropertyPredicateOperator Operator { get; set; } = PropertyPredicateOperator.Equals;
        public string? Value { get; set; }
        public bool CaseSensitive { get; set; }

        public ExportPropertyPredicate Clone() => new()
        {
            PropertyPath = PropertyPath,
            Operator = Operator,
            Value = Value,
            CaseSensitive = CaseSensitive
        };

        public void Validate(List<string> errors)
        {
            if (string.IsNullOrWhiteSpace(PropertyPath))
            {
                errors.Add("Property predicate requires a non-empty PropertyPath.");
            }

            if (Operator == PropertyPredicateOperator.Regex && !string.IsNullOrEmpty(Value))
            {
                try
                {
                    _ = ExportFilterEvaluator.GetOrCreateSafeRegex(Value, CaseSensitive);
                }
                catch (ArgumentException ex)
                {
                    errors.Add($"Invalid regex in property predicate '{PropertyPath}': {ex.Message}");
                }
            }
        }
    }

    public sealed class ExportFilterSpec
    {
        public List<ClassIDType> IncludeTypes { get; set; } = new();
        public List<ClassIDType> ExcludeTypes { get; set; } = new();
        public List<ExportStringMatcher> NamePatterns { get; set; } = new();
        public List<ExportStringMatcher> ContainerPatterns { get; set; } = new();
        public List<ExportStringMatcher> SourceFilePatterns { get; set; } = new();
        public long? MinByteSize { get; set; }
        public long? MaxByteSize { get; set; }
        public ExportDependencyFilterSpec? Dependencies { get; set; }
        public List<ExportPropertyPredicate> PropertyPredicates { get; set; } = new();

        public ExportFilterSpec Clone() => new()
        {
            IncludeTypes = new List<ClassIDType>(IncludeTypes),
            ExcludeTypes = new List<ClassIDType>(ExcludeTypes),
            NamePatterns = NamePatterns.Select(m => m.Clone()).ToList(),
            ContainerPatterns = ContainerPatterns.Select(m => m.Clone()).ToList(),
            SourceFilePatterns = SourceFilePatterns.Select(m => m.Clone()).ToList(),
            MinByteSize = MinByteSize,
            MaxByteSize = MaxByteSize,
            Dependencies = Dependencies?.Clone(),
            PropertyPredicates = PropertyPredicates.Select(p => p.Clone()).ToList()
        };

        public void Validate(List<string> errors)
        {
            if (MinByteSize.HasValue && MinByteSize.Value < 0)
            {
                errors.Add("Filter.MinByteSize cannot be negative.");
            }

            if (MaxByteSize.HasValue && MaxByteSize.Value < 0)
            {
                errors.Add("Filter.MaxByteSize cannot be negative.");
            }

            if (MinByteSize.HasValue && MaxByteSize.HasValue && MinByteSize.Value > MaxByteSize.Value)
            {
                errors.Add("Filter.MinByteSize cannot be greater than Filter.MaxByteSize.");
            }

            foreach (var matcher in NamePatterns)
            {
                matcher.Validate(errors, "Filter.NamePatterns");
            }

            foreach (var matcher in ContainerPatterns)
            {
                matcher.Validate(errors, "Filter.ContainerPatterns");
            }

            foreach (var matcher in SourceFilePatterns)
            {
                matcher.Validate(errors, "Filter.SourceFilePatterns");
            }

            if (Dependencies != null && Dependencies.MaxDepth <= 0)
            {
                errors.Add("Filter.Dependencies.MaxDepth must be positive.");
            }

            foreach (var predicate in PropertyPredicates)
            {
                predicate.Validate(errors);
            }
        }
    }

    public static class ExportFilterEvaluator
    {
        private const int RegexCacheCapacity = 128;
        private const int PathSegmentCacheCapacity = 256;
        private const int MemberCacheCapacity = 512;
        private static readonly TimeSpan RegexFallbackTimeout = TimeSpan.FromMilliseconds(250);
        private static readonly BoundedLruCache<(string Pattern, bool CaseSensitive), Regex> RegexCache = new(RegexCacheCapacity);
        private static readonly BoundedLruCache<string, string[]> PathSegmentCache = new(PathSegmentCacheCapacity, StringComparer.Ordinal);
        private static readonly BoundedLruCache<(Type TargetType, string Segment), ResolvedMember> MemberCache = new(MemberCacheCapacity);

        private readonly record struct ResolvedMember(FieldInfo? Field, PropertyInfo? Property);

        private sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
        {
            private readonly int _capacity;
            private readonly object _sync = new();
            private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;
            private readonly LinkedList<(TKey Key, TValue Value)> _lru = new();

            public BoundedLruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
            {
                _capacity = Math.Max(1, capacity);
                _map = new Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>>(Math.Min(_capacity, 64), comparer);
            }

            public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory)
            {
                lock (_sync)
                {
                    if (_map.TryGetValue(key, out var existing))
                    {
                        _lru.Remove(existing);
                        _lru.AddFirst(existing);
                        return existing.Value.Value;
                    }
                }

                var created = factory(key);

                lock (_sync)
                {
                    if (_map.TryGetValue(key, out var existing))
                    {
                        _lru.Remove(existing);
                        _lru.AddFirst(existing);
                        return existing.Value.Value;
                    }

                    if (_map.Count >= _capacity && _lru.Last != null)
                    {
                        var tail = _lru.Last;
                        _lru.RemoveLast();
                        _map.Remove(tail.Value.Key);
                    }

                    var node = new LinkedListNode<(TKey Key, TValue Value)>((key, created));
                    _lru.AddFirst(node);
                    _map[key] = node;
                    return created;
                }
            }
        }

        private sealed class PreparedArenaMatcher
        {
            public readonly ExportStringMatcher Matcher;
            public readonly bool IsCaseInsensitiveSubstring;
            public readonly bool IsAsciiNeedle;
            public readonly bool CanMatchPureAscii;
            public readonly bool NeedleHasNoSeparator;
            public readonly byte[] UpperAsciiNeedle;
            public readonly bool[]? ContainerDirMask;
            public readonly bool EndsWithSeparator;

            public PreparedArenaMatcher(ExportStringMatcher matcher, AssetIndexArena? arena, bool buildContainerDirMask)
            {
                Matcher = matcher;
                var pattern = matcher.Pattern ?? string.Empty;
                if (pattern.Length > 0 && matcher.MatchKind == ExportMatchKind.Substring && !matcher.CaseSensitive)
                {
                    IsCaseInsensitiveSubstring = true;
                    EndsWithSeparator = pattern[^1] is '/' or '\\';
                    if (IsAllAscii(pattern.AsSpan()))
                    {
                        var bytes = new byte[pattern.Length];
                        for (int i = 0; i < pattern.Length; i++)
                        {
                            char c = pattern[i];
                            bytes[i] = (uint)(c - 'a') <= ('z' - 'a') ? (byte)(c - 32) : (byte)c;
                        }
                        UpperAsciiNeedle = bytes;
                        IsAsciiNeedle = true;
                        CanMatchPureAscii = true;
                        NeedleHasNoSeparator = ((ReadOnlySpan<byte>)bytes).IndexOfAny((byte)'/', (byte)'\\') < 0;
                    }
                    else
                    {
                        UpperAsciiNeedle = Array.Empty<byte>();
                        IsAsciiNeedle = false;
                        CanMatchPureAscii = AssetIndexArena.CanNeedleMatchPureAscii(pattern.AsSpan());
                        NeedleHasNoSeparator = pattern.AsSpan().IndexOfAny('/', '\\') < 0;
                    }

                    if (buildContainerDirMask && arena != null)
                    {
                        ContainerDirMask = arena.BuildContainerDirMatchMask(pattern.AsSpan());
                    }
                }
                else
                {
                    UpperAsciiNeedle = Array.Empty<byte>();
                }
            }

            private static bool IsAllAscii(ReadOnlySpan<char> value)
            {
                for (int i = 0; i < value.Length; i++)
                {
                    if (value[i] >= 0x80)
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        internal static Regex GetOrCreateSafeRegex(string pattern, bool caseSensitive)
        {
            return RegexCache.GetOrAdd((pattern, caseSensitive), static key =>
            {
                var baseOpts = RegexOptions.CultureInvariant | RegexOptions.Compiled;
                if (!key.CaseSensitive)
                {
                    baseOpts |= RegexOptions.IgnoreCase;
                }

                try
                {
                    var nonBacktrackingOpts = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
                    if (!key.CaseSensitive)
                    {
                        nonBacktrackingOpts |= RegexOptions.IgnoreCase;
                    }

                    return new Regex(key.Pattern, nonBacktrackingOpts);
                }
                catch (NotSupportedException)
                {
                    return new Regex(key.Pattern, baseOpts, RegexFallbackTimeout);
                }
            });
        }

        internal static bool IsSafeRegexMatch(string input, string pattern, bool caseSensitive, string context)
        {
            Regex regex;
            try
            {
                regex = GetOrCreateSafeRegex(pattern, caseSensitive);
            }
            catch (ArgumentException ex)
            {
                Logger.Warning($"Invalid regex in {context} ('{pattern}'): {ex.Message}");
                return false;
            }

            try
            {
                return regex.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                Logger.Warning($"Regex match timed out in {context} for pattern '{pattern}'; skipping item.");
                return false;
            }
        }

        public static List<AssetHandle> SelectHandles(
            AssetsManager assetsManager,
            ExportFilterSpec? filter,
            IBatchDependencyResolver? dependencyResolver = null,
            ISet<ClassIDType>? defaultExportableTypes = null)
        {
            return SelectHandles(assetsManager, filter, dependencyResolver, defaultExportableTypes, CancellationToken.None);
        }

        public static List<AssetHandle> SelectHandles(
            AssetsManager assetsManager,
            ExportFilterSpec? filter,
            IBatchDependencyResolver? dependencyResolver,
            ISet<ClassIDType>? defaultExportableTypes,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(assetsManager);
            cancellationToken.ThrowIfCancellationRequested();

            var spec = filter ?? new ExportFilterSpec();
            var includeTypes = spec.IncludeTypes.Count > 0
                ? new HashSet<ClassIDType>(spec.IncludeTypes)
                : (defaultExportableTypes != null ? new HashSet<ClassIDType>(defaultExportableTypes) : null);
            var excludeTypes = spec.ExcludeTypes.Count > 0
                ? new HashSet<ClassIDType>(spec.ExcludeTypes)
                : null;

            bool hasDependencySelection = spec.Dependencies != null
                && spec.Dependencies.Direction != DependencySelectionDirection.None;

            if (hasDependencySelection && dependencyResolver == null)
            {
                throw new InvalidOperationException(
                    "Dependency filtering was requested, but no IBatchDependencyResolver was supplied.");
            }

            if (includeTypes != null && includeTypes.Count == 0)
            {
                return new List<AssetHandle>();
            }

            var arena = assetsManager.ProjectIndex?.Arena;
            if (arena != null && arena.Count > 0)
            {
                return SelectHandlesFromArena(
                    assetsManager,
                    arena,
                    spec,
                    includeTypes,
                    excludeTypes,
                    hasDependencySelection,
                    dependencyResolver,
                    cancellationToken);
            }

            var allHandles = CanonicalSort(GetAllHandles(assetsManager));
            if (allHandles.Count == 0)
            {
                return allHandles;
            }

            var seeds = new List<AssetHandle>(allHandles.Count);
            for (int i = 0; i < allHandles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var handle = allHandles[i];
                if (!MatchesTypeFilter(handle.Type, includeTypes, excludeTypes))
                {
                    continue;
                }

                if (!MatchesMetadataFilter(handle, spec))
                {
                    continue;
                }

                if (spec.PropertyPredicates.Count > 0)
                {
                    var obj = handle.RealObject ?? assetsManager.ResolveHandle(handle);
                    if (obj == null || !MatchesAllPropertyPredicates(obj, spec.PropertyPredicates))
                    {
                        continue;
                    }
                }

                seeds.Add(handle);
            }

            if (!hasDependencySelection)
            {
                return seeds;
            }

            var depSpec = spec.Dependencies!;
            var handleByKey = new Dictionary<BatchAssetKey, AssetHandle>(allHandles.Count);
            for (int i = 0; i < allHandles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var h = allHandles[i];
                var key = dependencyResolver!.GetAssetKey(h);
                handleByKey.TryAdd(key, h);
            }

            var selectedKeys = ExpandDependencyKeys(seeds, depSpec, dependencyResolver!, cancellationToken);
            var result = new List<AssetHandle>(selectedKeys.Count);
            foreach (var key in selectedKeys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!handleByKey.TryGetValue(key, out var handle))
                {
                    continue;
                }

                if (excludeTypes != null && excludeTypes.Contains(handle.Type))
                {
                    continue;
                }

                if (depSpec.ApplyTypeFilterAfterDependencies
                    && includeTypes != null
                    && !includeTypes.Contains(handle.Type))
                {
                    continue;
                }

                result.Add(handle);
            }

            return CanonicalSort(result);
        }

        private static List<AssetHandle> SelectHandlesFromArena(
            AssetsManager assetsManager,
            AssetIndexArena arena,
            ExportFilterSpec spec,
            HashSet<ClassIDType>? includeTypes,
            HashSet<ClassIDType>? excludeTypes,
            bool hasDependencySelection,
            IBatchDependencyResolver? dependencyResolver,
            CancellationToken cancellationToken)
        {
            List<ClassIDType>? effectiveIncludeList = null;
            if (includeTypes != null)
            {
                effectiveIncludeList = new List<ClassIDType>(includeTypes.Count);
                foreach (var type in includeTypes)
                {
                    if (excludeTypes == null || !excludeTypes.Contains(type))
                    {
                        effectiveIncludeList.Add(type);
                    }
                }

                if (effectiveIncludeList.Count == 0)
                {
                    return new List<AssetHandle>();
                }
            }

            var nameMatchers = PrepareArenaMatchers(spec.NamePatterns, arena: null, buildContainerDirMask: false);
            var containerMatchers = PrepareArenaMatchers(spec.ContainerPatterns, arena, buildContainerDirMask: true);
            var minSize = spec.MinByteSize;
            var maxSize = spec.MaxByteSize;
            bool hasSourceFileFilter = spec.SourceFilePatterns.Count > 0;
            bool hasRegexMatcher = HasAnyRegexMatcher(spec.NamePatterns) || HasAnyRegexMatcher(spec.ContainerPatterns);
            int cancelStride = hasRegexMatcher ? 256 : 4096;

            int[]? candidateIndices = null;
            if (effectiveIncludeList != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var combinedBucket = effectiveIncludeList.Count == 1
                    ? arena.GetIndicesForClassSnapshot(effectiveIncludeList[0])
                    : arena.GetIndicesForClassesSnapshot(effectiveIncludeList);
                if (combinedBucket.Length == 0)
                {
                    return new List<AssetHandle>();
                }

                candidateIndices = combinedBucket;
            }

            var matchedIndices = arena.ExecuteReadLocked(
                (CandidateIndices: candidateIndices, IncludeTypes: includeTypes, ExcludeTypes: excludeTypes, MinSize: minSize, MaxSize: maxSize, HasSourceFileFilter: hasSourceFileFilter, SourceFilePatterns: spec.SourceFilePatterns, NameMatchers: nameMatchers, ContainerMatchers: containerMatchers, CancelStride: cancelStride, Token: cancellationToken),
                static (view, state) =>
                {
                    bool[]? originMask = null;
                    if (state.HasSourceFileFilter)
                    {
                        var originCount = view.OriginCount;
                        originMask = new bool[originCount + 1];
                        var anyOriginMatched = false;
                        for (int oid = 0; oid <= originCount; oid++)
                        {
                            var origin = view.GetOriginById(oid);
                            if (MatchesAny(origin.SerializedFileName, state.SourceFilePatterns)
                                || MatchesAny(origin.OriginalPath, state.SourceFilePatterns))
                            {
                                originMask[oid] = true;
                                anyOriginMatched = true;
                            }
                        }

                        if (!anyOriginMatched)
                        {
                            return new List<int>(0);
                        }
                    }

                    var matched = new List<int>();
                    var total = state.CandidateIndices != null ? state.CandidateIndices.Length : view.Count;
                    var checkTypes = state.IncludeTypes != null || state.ExcludeTypes != null;

                    for (int i = 0; i < total; i++)
                    {
                        if ((i & (state.CancelStride - 1)) == 0)
                        {
                            state.Token.ThrowIfCancellationRequested();
                        }

                        var idx = state.CandidateIndices != null ? state.CandidateIndices[i] : i;
                        if (checkTypes && !MatchesTypeFilter(view.GetType(idx), state.IncludeTypes, state.ExcludeTypes))
                        {
                            continue;
                        }

                        if (state.MinSize.HasValue || state.MaxSize.HasValue)
                        {
                            var size = view.GetByteSize(idx);
                            if (state.MinSize.HasValue && size < state.MinSize.Value)
                            {
                                continue;
                            }

                            if (state.MaxSize.HasValue && size > state.MaxSize.Value)
                            {
                                continue;
                            }
                        }

                        if (originMask != null)
                        {
                            var originId = view.GetOriginId(idx);
                            if ((uint)originId >= (uint)originMask.Length || !originMask[originId])
                            {
                                continue;
                            }
                        }

                        if (state.NameMatchers != null && !MatchesAnyArenaName(view, idx, state.NameMatchers))
                        {
                            continue;
                        }

                        if (state.ContainerMatchers != null && !MatchesAnyArenaContainer(view, idx, state.ContainerMatchers))
                        {
                            continue;
                        }

                        matched.Add(idx);
                    }

                    return matched;
                });

            var seeds = new List<AssetHandle>(matchedIndices.Count);
            var hasPropertyPredicates = spec.PropertyPredicates.Count > 0;
            for (int i = 0; i < matchedIndices.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var handle = arena.MaterializeHandle(matchedIndices[i]);
                if (hasPropertyPredicates)
                {
                    var obj = handle.RealObject ?? assetsManager.ResolveHandle(handle);
                    if (obj == null || !MatchesAllPropertyPredicates(obj, spec.PropertyPredicates))
                    {
                        continue;
                    }
                }

                seeds.Add(handle);
            }

            if (!hasDependencySelection)
            {
                return CanonicalSort(seeds);
            }

            var depSpec = spec.Dependencies!;
            var selectedKeys = ExpandDependencyKeys(seeds, depSpec, dependencyResolver!, cancellationToken);
            var result = new List<AssetHandle>(selectedKeys.Count);
            foreach (var key in selectedKeys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidatesForPath = arena.GetIndicesByPathIdSnapshot(key.PathId);
                AssetHandle? bestHandle = null;
                for (int i = 0; i < candidatesForPath.Length; i++)
                {
                    var candidate = arena.MaterializeHandle(candidatesForPath[i]);
                    if (!dependencyResolver!.GetAssetKey(candidate).Equals(key))
                    {
                        continue;
                    }

                    if (bestHandle == null || CompareCanonical(candidate, bestHandle) < 0)
                    {
                        bestHandle = candidate;
                    }
                }

                if (bestHandle == null)
                {
                    continue;
                }

                if (excludeTypes != null && excludeTypes.Contains(bestHandle.Type))
                {
                    continue;
                }

                if (depSpec.ApplyTypeFilterAfterDependencies
                    && includeTypes != null
                    && !includeTypes.Contains(bestHandle.Type))
                {
                    continue;
                }

                result.Add(bestHandle);
            }

            return CanonicalSort(result);
        }

        private static HashSet<BatchAssetKey> ExpandDependencyKeys(
            List<AssetHandle> seeds,
            ExportDependencyFilterSpec depSpec,
            IBatchDependencyResolver dependencyResolver,
            CancellationToken cancellationToken)
        {
            var selectedKeys = new HashSet<BatchAssetKey>();
            for (int i = 0; i < seeds.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var seedKey = dependencyResolver.GetAssetKey(seeds[i]);
                if (depSpec.IncludeSeeds)
                {
                    selectedKeys.Add(seedKey);
                }

                if (depSpec.Direction is DependencySelectionDirection.Forward or DependencySelectionDirection.Both)
                {
                    var deps = dependencyResolver.GetDependencies(
                        seedKey,
                        depSpec.Transitive,
                        depSpec.MaxDepth,
                        depSpec.IncludeHeuristics);
                    foreach (var depKey in deps)
                    {
                        selectedKeys.Add(depKey);
                    }
                }

                if (depSpec.Direction is DependencySelectionDirection.Reverse or DependencySelectionDirection.Both)
                {
                    var consumers = dependencyResolver.GetConsumers(
                        seedKey,
                        depSpec.Transitive,
                        depSpec.MaxDepth,
                        depSpec.IncludeHeuristics);
                    foreach (var consumerKey in consumers)
                    {
                        selectedKeys.Add(consumerKey);
                    }
                }
            }

            return selectedKeys;
        }

        private static PreparedArenaMatcher[]? PrepareArenaMatchers(
            List<ExportStringMatcher> matchers,
            AssetIndexArena? arena,
            bool buildContainerDirMask)
        {
            if (matchers.Count == 0)
            {
                return null;
            }

            var prepared = new PreparedArenaMatcher[matchers.Count];
            for (int i = 0; i < matchers.Count; i++)
            {
                prepared[i] = new PreparedArenaMatcher(matchers[i], arena, buildContainerDirMask);
            }

            return prepared;
        }

        private static bool HasAnyRegexMatcher(List<ExportStringMatcher> matchers)
        {
            for (int i = 0; i < matchers.Count; i++)
            {
                if (matchers[i].MatchKind == ExportMatchKind.Regex)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesAnyArenaName(
            AssetIndexArena.ArenaReadView view,
            int arenaIndex,
            PreparedArenaMatcher[] matchers)
        {
            string? materialized = null;
            for (int i = 0; i < matchers.Length; i++)
            {
                var p = matchers[i];
                if (p.IsCaseInsensitiveSubstring)
                {
                    if (view.NameContainsOrdinalIgnoreCase(
                        arenaIndex,
                        p.UpperAsciiNeedle,
                        p.Matcher.Pattern.AsSpan(),
                        p.IsAsciiNeedle,
                        p.CanMatchPureAscii))
                    {
                        return true;
                    }
                }
                else
                {
                    materialized ??= view.GetName(arenaIndex);
                    if (p.Matcher.IsMatch(materialized))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool MatchesAnyArenaContainer(
            AssetIndexArena.ArenaReadView view,
            int arenaIndex,
            PreparedArenaMatcher[] matchers)
        {
            string? materialized = null;
            var dirId = view.GetContainerDirId(arenaIndex);
            for (int i = 0; i < matchers.Length; i++)
            {
                var p = matchers[i];
                if (p.IsCaseInsensitiveSubstring)
                {
                    var mask = p.ContainerDirMask;
                    if (mask != null && (uint)dirId < (uint)mask.Length)
                    {
                        if (mask[dirId])
                        {
                            return true;
                        }

                        if (p.EndsWithSeparator)
                        {
                            continue;
                        }

                        if (view.ContainerContainsOrdinalIgnoreCase(
                            arenaIndex,
                            mask,
                            p.UpperAsciiNeedle,
                            p.Matcher.Pattern.AsSpan(),
                            p.IsAsciiNeedle,
                            p.CanMatchPureAscii,
                            p.NeedleHasNoSeparator))
                        {
                            return true;
                        }
                    }
                    else if (view.ContainerContainsOrdinalIgnoreCase(
                        arenaIndex,
                        p.UpperAsciiNeedle,
                        p.Matcher.Pattern.AsSpan(),
                        p.IsAsciiNeedle,
                        p.CanMatchPureAscii))
                    {
                        return true;
                    }
                }
                else
                {
                    materialized ??= view.GetContainer(arenaIndex);
                    if (p.Matcher.IsMatch(materialized))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static int CompareCanonical(AssetHandle left, AssetHandle right)
        {
            int cmp = StringComparer.Ordinal.Compare(left.SerializedFileName ?? string.Empty, right.SerializedFileName ?? string.Empty);
            if (cmp != 0) return cmp;
            cmp = StringComparer.Ordinal.Compare(left.OriginalPath ?? string.Empty, right.OriginalPath ?? string.Empty);
            if (cmp != 0) return cmp;
            cmp = left.PathID.CompareTo(right.PathID);
            if (cmp != 0) return cmp;
            cmp = ((int)left.Type).CompareTo((int)right.Type);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(left.Name ?? string.Empty, right.Name ?? string.Empty);
        }

        public static List<AssetHandle> GetAllHandles(AssetsManager assetsManager)
        {
            ArgumentNullException.ThrowIfNull(assetsManager);

            var indexed = assetsManager.ProjectIndex.GetHandles().ToList();
            if (indexed.Count > 0)
            {
                return indexed;
            }

            var result = new List<AssetHandle>();
            if (assetsManager.assetsFileList == null || assetsManager.assetsFileList.Count == 0)
            {
                return result;
            }

            var fileSnapshots = new List<(SerializedFile File, Object[] Objects)>(assetsManager.assetsFileList.Count);
            var containers = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
            for (int f = 0; f < assetsManager.assetsFileList.Count; f++)
            {
                var file = assetsManager.assetsFileList[f];
                if (file == null)
                {
                    continue;
                }

                var objects = file.SnapshotObjects();
                fileSnapshots.Add((file, objects));
                for (int i = 0; i < objects.Length; i++)
                {
                    if (objects[i] is AssetBundle bundle && bundle.m_Container != null)
                    {
                        foreach (var kv in bundle.m_Container)
                        {
                            if (kv.Value?.asset != null && kv.Value.asset.TryGet(out var target) && target != null)
                            {
                                containers.TryAdd(target, kv.Key ?? string.Empty);
                            }
                        }
                    }
                    else if (objects[i] is ResourceManager rm && rm.m_Container != null)
                    {
                        foreach (var kv in rm.m_Container)
                        {
                            if (kv.Value != null && kv.Value.TryGet(out var target) && target != null)
                            {
                                containers.TryAdd(target, kv.Key ?? string.Empty);
                            }
                        }
                    }
                }
            }

            for (int f = 0; f < fileSnapshots.Count; f++)
            {
                var (file, objects) = fileSnapshots[f];
                var origin = AssetHandleOrigin.Intern(file);
                for (int i = 0; i < objects.Length; i++)
                {
                    var obj = objects[i];
                    if (obj == null)
                    {
                        continue;
                    }

                    file.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info);
                    string name = obj is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                        ? named.m_Name
                        : string.Empty;
                    containers.TryGetValue(obj, out string? container);

                    result.Add(AssetHandle.CreateWithOrigin(
                        origin,
                        uniqueId: null,
                        pathId: obj.m_PathID,
                        name: name,
                        type: obj.type,
                        container: container ?? string.Empty,
                        byteStart: info?.byteStart ?? 0,
                        byteSize: info?.byteSize ?? 0,
                        sourceFile: file,
                        realObject: obj));
                }
            }

            return result;
        }

        public static List<AssetHandle> CanonicalSort(IEnumerable<AssetHandle> handles)
        {
            return handles
                .OrderBy(h => h.SerializedFileName ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(h => h.OriginalPath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(h => h.PathID)
                .ThenBy(h => (int)h.Type)
                .ThenBy(h => h.Name ?? string.Empty, StringComparer.Ordinal)
                .ToList();
        }

        private static bool MatchesTypeFilter(
            ClassIDType assetType,
            HashSet<ClassIDType>? includeTypes,
            HashSet<ClassIDType>? excludeTypes)
        {
            if (includeTypes != null && !includeTypes.Contains(assetType))
            {
                return false;
            }

            if (excludeTypes != null && excludeTypes.Contains(assetType))
            {
                return false;
            }

            return true;
        }

        private static bool MatchesMetadataFilter(AssetHandle handle, ExportFilterSpec spec)
        {
            if (spec.MinByteSize.HasValue && handle.ByteSize < spec.MinByteSize.Value)
            {
                return false;
            }

            if (spec.MaxByteSize.HasValue && handle.ByteSize > spec.MaxByteSize.Value)
            {
                return false;
            }

            if (spec.NamePatterns.Count > 0 && !MatchesAny(handle.Name, spec.NamePatterns))
            {
                return false;
            }

            if (spec.ContainerPatterns.Count > 0 && !MatchesAny(handle.Container, spec.ContainerPatterns))
            {
                return false;
            }

            if (spec.SourceFilePatterns.Count > 0
                && !MatchesAny(handle.SerializedFileName, spec.SourceFilePatterns)
                && !MatchesAny(handle.OriginalPath, spec.SourceFilePatterns))
            {
                return false;
            }

            return true;
        }

        private static bool MatchesAny(string? candidate, List<ExportStringMatcher> matchers)
        {
            for (int i = 0; i < matchers.Count; i++)
            {
                if (matchers[i].IsMatch(candidate))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool MatchesAllPropertyPredicates(Object obj, IReadOnlyList<ExportPropertyPredicate> predicates)
        {
            if (predicates == null || predicates.Count == 0)
            {
                return true;
            }

            OrderedDictionary? typeTreeDict = null;
            bool triedTypeTree = false;

            for (int i = 0; i < predicates.Count; i++)
            {
                var predicate = predicates[i];
                bool found = TryResolveObjectProperty(obj, predicate.PropertyPath, out object? rawValue);
                if (!found)
                {
                    if (!triedTypeTree)
                    {
                        triedTypeTree = true;
                        try
                        {
                            typeTreeDict = obj.ToType();
                        }
                        catch
                        {
                            typeTreeDict = null;
                        }
                    }

                    if (typeTreeDict != null)
                    {
                        found = TryResolveDictionaryPath(typeTreeDict, predicate.PropertyPath, out rawValue);
                    }
                }

                if (!EvaluatePredicate(found, rawValue, predicate))
                {
                    return false;
                }
            }

            return true;
        }

        private static string[] GetPathSegments(string propertyPath)
        {
            return PathSegmentCache.GetOrAdd(
                propertyPath,
                static path => path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        private static ResolvedMember GetResolvedMember(Type type, string segment)
        {
            return MemberCache.GetOrAdd((type, segment), static key =>
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
                var field = key.TargetType.GetField(key.Segment, flags);
                if (field != null)
                {
                    return new ResolvedMember(field, null);
                }

                var prop = key.TargetType.GetProperty(key.Segment, flags);
                if (prop != null && prop.GetIndexParameters().Length == 0)
                {
                    return new ResolvedMember(null, prop);
                }

                return default;
            });
        }

        private static bool TryResolveObjectProperty(Object obj, string propertyPath, out object? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(propertyPath))
            {
                return false;
            }

            var segments = GetPathSegments(propertyPath);
            if (segments.Length == 0)
            {
                return false;
            }

            object? current = obj;
            for (int i = 0; i < segments.Length; i++)
            {
                if (current == null)
                {
                    return false;
                }

                string seg = segments[i];
                if (current is IDictionary dict)
                {
                    if (!TryGetDictionaryValue(dict, seg, out current))
                    {
                        return false;
                    }
                    continue;
                }

                var member = GetResolvedMember(current.GetType(), seg);
                if (member.Field != null)
                {
                    current = member.Field.GetValue(current);
                    continue;
                }

                if (member.Property != null)
                {
                    current = member.Property.GetValue(current);
                    continue;
                }

                return false;
            }

            value = current;
            return true;
        }

        private static bool TryResolveDictionaryPath(OrderedDictionary root, string propertyPath, out object? value)
        {
            value = null;
            var segments = GetPathSegments(propertyPath);
            if (segments.Length == 0)
            {
                return false;
            }

            object? current = root;
            for (int i = 0; i < segments.Length; i++)
            {
                if (current is not IDictionary dict)
                {
                    return false;
                }

                if (!TryGetDictionaryValue(dict, segments[i], out current))
                {
                    return false;
                }
            }

            value = current;
            return true;
        }

        private static bool TryGetDictionaryValue(IDictionary dict, string key, out object? value)
        {
            if (dict.Contains(key))
            {
                value = dict[key];
                return true;
            }

            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key is string s && string.Equals(s, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }

            value = null;
            return false;
        }

        private static bool EvaluatePredicate(bool found, object? rawValue, ExportPropertyPredicate predicate)
        {
            switch (predicate.Operator)
            {
                case PropertyPredicateOperator.Exists:
                    return found && rawValue != null;
                case PropertyPredicateOperator.NotExists:
                    return !found || rawValue == null;
            }

            if (!found || rawValue == null)
            {
                return false;
            }

            string expected = predicate.Value ?? string.Empty;
            string actualText = Convert.ToString(rawValue, CultureInfo.InvariantCulture) ?? string.Empty;
            StringComparison cmp = predicate.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

            switch (predicate.Operator)
            {
                case PropertyPredicateOperator.Equals:
                    if (TryCompareNumeric(rawValue, expected, out int eqCmp))
                    {
                        return eqCmp == 0;
                    }
                    return string.Equals(actualText, expected, cmp);

                case PropertyPredicateOperator.NotEquals:
                    if (TryCompareNumeric(rawValue, expected, out int neqCmp))
                    {
                        return neqCmp != 0;
                    }
                    return !string.Equals(actualText, expected, cmp);

                case PropertyPredicateOperator.Contains:
                    return actualText.Contains(expected, cmp);

                case PropertyPredicateOperator.GreaterThan:
                    return TryCompareNumeric(rawValue, expected, out int gtCmp) && gtCmp > 0;

                case PropertyPredicateOperator.GreaterThanOrEqual:
                    return TryCompareNumeric(rawValue, expected, out int gteCmp) && gteCmp >= 0;

                case PropertyPredicateOperator.LessThan:
                    return TryCompareNumeric(rawValue, expected, out int ltCmp) && ltCmp < 0;

                case PropertyPredicateOperator.LessThanOrEqual:
                    return TryCompareNumeric(rawValue, expected, out int lteCmp) && lteCmp <= 0;

                case PropertyPredicateOperator.Regex:
                    return IsSafeRegexMatch(actualText, expected, predicate.CaseSensitive, $"PropertyPredicate:{predicate.PropertyPath}");

                default:
                    return false;
            }
        }

        private static bool TryCompareNumeric(object rawValue, string expectedText, out int comparison)
        {
            comparison = 0;
            if (string.IsNullOrWhiteSpace(expectedText))
            {
                return false;
            }

            const NumberStyles intStyles = NumberStyles.Integer | NumberStyles.AllowThousands;
            const NumberStyles floatStyles = NumberStyles.Float | NumberStyles.AllowThousands;

            switch (rawValue)
            {
                case sbyte v:
                    return TryCompareSignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case byte v:
                    return TryCompareSignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case short v:
                    return TryCompareSignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case ushort v:
                    return TryCompareSignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case int v:
                    return TryCompareSignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case uint v:
                    return TryCompareSignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case long v:
                    return TryCompareSignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case ulong v:
                    return TryCompareUnsignedInt64(v, expectedText, intStyles, floatStyles, out comparison);
                case decimal v:
                    if (decimal.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out decimal expDec))
                    {
                        comparison = v.CompareTo(expDec);
                        return true;
                    }
                    if (double.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out double expDoubleFromDec))
                    {
                        comparison = ((double)v).CompareTo(expDoubleFromDec);
                        return true;
                    }
                    return false;
                case float v:
                    if (double.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out double expDoubleFromFloat))
                    {
                        comparison = ((double)v).CompareTo(expDoubleFromFloat);
                        return true;
                    }
                    return false;
                case double v:
                    if (double.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out double expDouble))
                    {
                        comparison = v.CompareTo(expDouble);
                        return true;
                    }
                    return false;
                default:
                    string? text = Convert.ToString(rawValue, CultureInfo.InvariantCulture);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return false;
                    }

                    if (long.TryParse(text, intStyles, CultureInfo.InvariantCulture, out long actualLong))
                    {
                        return TryCompareSignedInt64(actualLong, expectedText, intStyles, floatStyles, out comparison);
                    }

                    if (ulong.TryParse(text, intStyles, CultureInfo.InvariantCulture, out ulong actualUlong))
                    {
                        return TryCompareUnsignedInt64(actualUlong, expectedText, intStyles, floatStyles, out comparison);
                    }

                    if (decimal.TryParse(text, floatStyles, CultureInfo.InvariantCulture, out decimal actualDec)
                        && decimal.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out decimal expDecParsed))
                    {
                        comparison = actualDec.CompareTo(expDecParsed);
                        return true;
                    }

                    if (double.TryParse(text, floatStyles, CultureInfo.InvariantCulture, out double actualDouble)
                        && double.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out double expDoubleParsed))
                    {
                        comparison = actualDouble.CompareTo(expDoubleParsed);
                        return true;
                    }

                    return false;
            }
        }

        private static bool TryCompareSignedInt64(
            long actual,
            string expectedText,
            NumberStyles intStyles,
            NumberStyles floatStyles,
            out int comparison)
        {
            if (long.TryParse(expectedText, intStyles, CultureInfo.InvariantCulture, out long expLong))
            {
                comparison = actual.CompareTo(expLong);
                return true;
            }

            if (ulong.TryParse(expectedText, intStyles, CultureInfo.InvariantCulture, out ulong expUlong))
            {
                comparison = actual < 0 ? -1 : ((ulong)actual).CompareTo(expUlong);
                return true;
            }

            if (decimal.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out decimal expDec))
            {
                comparison = ((decimal)actual).CompareTo(expDec);
                return true;
            }

            if (double.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out double expDouble))
            {
                comparison = ((double)actual).CompareTo(expDouble);
                return true;
            }

            comparison = 0;
            return false;
        }

        private static bool TryCompareUnsignedInt64(
            ulong actual,
            string expectedText,
            NumberStyles intStyles,
            NumberStyles floatStyles,
            out int comparison)
        {
            if (ulong.TryParse(expectedText, intStyles, CultureInfo.InvariantCulture, out ulong expUlong))
            {
                comparison = actual.CompareTo(expUlong);
                return true;
            }

            if (long.TryParse(expectedText, intStyles, CultureInfo.InvariantCulture, out long expLong))
            {
                comparison = expLong < 0 ? 1 : actual.CompareTo((ulong)expLong);
                return true;
            }

            if (decimal.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out decimal expDec))
            {
                comparison = ((decimal)actual).CompareTo(expDec);
                return true;
            }

            if (double.TryParse(expectedText, floatStyles, CultureInfo.InvariantCulture, out double expDouble))
            {
                comparison = ((double)actual).CompareTo(expDouble);
                return true;
            }

            comparison = 0;
            return false;
        }
    }
}
