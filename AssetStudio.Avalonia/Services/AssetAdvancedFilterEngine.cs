#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.ProjectStorage;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Lightweight, allocation-free evaluation target for advanced asset filtering.
/// </summary>
public readonly record struct AssetFilterTarget(
    string UniqueId,
    string Name,
    string TypeName,
    string SourceFile = "",
    string Container = "",
    long PathId = 0,
    long ByteSize = 0,
    bool IsBookmarked = false,
    bool IsModified = false);

/// <summary>
/// Result of parsing inline query text into structured filter tokens, compiled regexes,
/// and non-throwing syntax diagnostics.
/// </summary>
public sealed class ParsedAssetFilterQuery
{
    public string RawQuery { get; init; } = string.Empty;
    public bool UseRegex { get; init; }
    public IReadOnlyList<string> IncludeTerms { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExcludeTerms { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> TypeTokens { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExcludeTypeTokens { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> FileTokens { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExcludeFileTokens { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ContainerTokens { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExcludeContainerTokens { get; init; } = Array.Empty<string>();
    public IReadOnlyList<long> PathIds { get; init; } = Array.Empty<long>();
    public long? MinByteSize { get; init; }
    public long? MaxByteSize { get; init; }
    public bool? FavoritesFilter { get; init; }
    public bool? ModifiedFilter { get; init; }
    public IReadOnlyList<Regex> CompiledIncludeRegexes { get; init; } = Array.Empty<Regex>();
    public IReadOnlyList<Regex> CompiledExcludeRegexes { get; init; } = Array.Empty<Regex>();
    internal IReadOnlyList<long> ExcludePathIds { get; init; } = Array.Empty<long>();
    internal long? NegatedMinByteSize { get; init; }
    internal long? NegatedMaxByteSize { get; init; }
    internal bool HasConflictingFavoritesFilter { get; init; }
    internal bool HasConflictingModifiedFilter { get; init; }
    public string? DiagnosticError { get; init; }

    public bool HasError => !string.IsNullOrEmpty(DiagnosticError);

    public bool HasStructuredTokens =>
        TypeTokens.Count > 0
        || ExcludeTypeTokens.Count > 0
        || FileTokens.Count > 0
        || ExcludeFileTokens.Count > 0
        || ContainerTokens.Count > 0
        || ExcludeContainerTokens.Count > 0
        || PathIds.Count > 0
        || ExcludePathIds.Count > 0
        || MinByteSize.HasValue
        || MaxByteSize.HasValue
        || NegatedMinByteSize.HasValue
        || NegatedMaxByteSize.HasValue
        || FavoritesFilter.HasValue
        || ModifiedFilter.HasValue
        || HasConflictingFavoritesFilter
        || HasConflictingModifiedFilter
        || ExcludeTerms.Count > 0;

    public bool IsEmpty =>
        IncludeTerms.Count == 0
        && !HasStructuredTokens;
}

/// <summary>
/// Combines structured UI filter options with inline query syntax.
/// </summary>
public sealed class AssetAdvancedFilterSpec
{
    private ParsedAssetFilterQuery? _cachedParsed;
    private IReadOnlyList<string>? _cachedStructuredTypes;

    public string QueryText { get; init; } = string.Empty;
    public string? TypeFilter { get; init; }
    public string? FileFilter { get; init; }
    public string? ContainerFilter { get; init; }
    public long? MinByteSize { get; init; }
    public long? MaxByteSize { get; init; }
    public bool UseRegex { get; init; }
    public bool FavoritesOnly { get; init; }
    public bool ModifiedOnly { get; init; }

    public static ParsedAssetFilterQuery Parse(string? queryText, bool useRegex = false)
        => AssetAdvancedFilterEngine.Parse(queryText, useRegex);

    public ParsedAssetFilterQuery GetParsed()
    {
        var cached = Volatile.Read(ref _cachedParsed);
        if (cached != null)
        {
            return cached;
        }

        var parsed = AssetAdvancedFilterEngine.Parse(QueryText, UseRegex);
        return Interlocked.CompareExchange(ref _cachedParsed, parsed, null) ?? parsed;
    }

    public string? DiagnosticError => GetParsed().DiagnosticError;

    public bool HasError => GetParsed().HasError;

    internal IReadOnlyList<string> GetStructuredTypes()
    {
        var cached = Volatile.Read(ref _cachedStructuredTypes);
        if (cached != null)
        {
            return cached;
        }

        var types = SplitTypeFilter(TypeFilter);
        return Interlocked.CompareExchange(ref _cachedStructuredTypes, types, null) ?? types;
    }

    private static IReadOnlyList<string> SplitTypeFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "All Types", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return Array.Empty<string>();
        }

        var parts = trimmed.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (!string.IsNullOrWhiteSpace(part)
                && !string.Equals(part, "All Types", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(part);
            }
        }

        return result;
    }
}

/// <summary>
/// Fast, deterministic parser and matcher supporting structured filter options and inline tokens:
/// <c>type:</c>, <c>file:</c>, <c>container:</c>, <c>pathid:</c>, <c>minsize:</c>, <c>maxsize:</c>,
/// <c>fav:</c>/<c>bookmarked:</c>, <c>mod:</c>/<c>modified:</c>, <c>-exclude</c>, quoted phrases,
/// and bounded-timeout regular expressions.
/// </summary>
public static class AssetAdvancedFilterEngine
{
    public static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(200);
    private const int ParallelFilterThreshold = 4096;
    private const int ParallelChunkSize = 2048;
    private const int RegexCacheCapacity = 128;
    private const int TypeMaskTableSize = 2048;

    private readonly record struct RegexCacheKey(string Pattern, long TimeoutTicks, bool Compiled);
    private static readonly object RegexCacheLock = new();
    private static readonly Dictionary<RegexCacheKey, LinkedListNode<(RegexCacheKey Key, Regex Value)>> RegexCacheMap = new();
    private static readonly LinkedList<(RegexCacheKey Key, Regex Value)> RegexCacheLru = new();
    private static readonly (ClassIDType Type, string Name)[] KnownClassTypes = BuildKnownClassTypes();

    private static (ClassIDType Type, string Name)[] BuildKnownClassTypes()
    {
        var values = Enum.GetValues<ClassIDType>();
        var seen = new HashSet<int>(values.Length);
        var list = new List<(ClassIDType Type, string Name)>(values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var val = values[i];
            if (seen.Add((int)val))
            {
                list.Add((val, AssetItem.GetCachedTypeString(val)));
            }
        }

        return list.ToArray();
    }

    internal static Regex CreateSafeRegex(string pattern, TimeSpan fallbackTimeout, bool compiled = false)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var effectiveTimeout = fallbackTimeout <= TimeSpan.Zero ? RegexMatchTimeout : fallbackTimeout;
        var key = new RegexCacheKey(pattern, effectiveTimeout.Ticks, compiled);

        lock (RegexCacheLock)
        {
            if (RegexCacheMap.TryGetValue(key, out var node))
            {
                RegexCacheLru.Remove(node);
                RegexCacheLru.AddFirst(node);
                return node.Value.Value;
            }
        }

        Regex regex;
        var nbOptions = RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (compiled)
        {
            nbOptions |= RegexOptions.Compiled;
        }

        try
        {
            regex = new Regex(pattern, nbOptions, effectiveTimeout);
        }
        catch (NotSupportedException)
        {
            var fbOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            if (compiled)
            {
                fbOptions |= RegexOptions.Compiled;
            }

            regex = new Regex(pattern, fbOptions, effectiveTimeout);
        }

        lock (RegexCacheLock)
        {
            if (RegexCacheMap.TryGetValue(key, out var existing))
            {
                RegexCacheLru.Remove(existing);
                RegexCacheLru.AddFirst(existing);
                return existing.Value.Value;
            }

            var newNode = new LinkedListNode<(RegexCacheKey Key, Regex Value)>((key, regex));
            RegexCacheLru.AddFirst(newNode);
            RegexCacheMap[key] = newNode;

            while (RegexCacheMap.Count > RegexCacheCapacity && RegexCacheLru.Last != null)
            {
                var last = RegexCacheLru.Last;
                RegexCacheLru.RemoveLast();
                RegexCacheMap.Remove(last.Value.Key);
            }
        }

        return regex;
    }

    public static AssetAdvancedFilterSpec FromSavedQuery(SavedFilterQueryEntry entry)
    {
        if (entry == null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        return new AssetAdvancedFilterSpec
        {
            QueryText = entry.QueryText ?? string.Empty,
            TypeFilter = entry.TypeFilter,
            ContainerFilter = entry.ContainerFilter,
            MinByteSize = entry.MinByteSize,
            MaxByteSize = entry.MaxByteSize,
            UseRegex = entry.UseRegex,
            FavoritesOnly = entry.FavoritesOnly,
            ModifiedOnly = entry.ModifiedOnly
        };
    }

    public static ParsedAssetFilterQuery Parse(string? queryText, bool useRegex = false)
    {
        var raw = queryText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ParsedAssetFilterQuery
            {
                RawQuery = raw,
                UseRegex = useRegex
            };
        }

        var tokens = Tokenize(raw, out var tokenizeError);
        var includeTerms = new List<string>();
        var excludeTerms = new List<string>();
        var typeTokens = new List<string>();
        var excludeTypeTokens = new List<string>();
        var fileTokens = new List<string>();
        var excludeFileTokens = new List<string>();
        var containerTokens = new List<string>();
        var excludeContainerTokens = new List<string>();
        var pathIds = new List<long>();
        var excludePathIds = new List<long>();
        long? minByteSize = null;
        long? maxByteSize = null;
        long? negatedMinByteSize = null;
        long? negatedMaxByteSize = null;
        bool? favoritesFilter = null;
        bool? modifiedFilter = null;
        var hasConflictingFavorites = false;
        var hasConflictingModified = false;
        string? diagnosticError = tokenizeError;

        foreach (var rawToken in tokens)
        {
            if (string.IsNullOrWhiteSpace(rawToken.Text))
            {
                continue;
            }

            var negated = rawToken.Negated;
            var text = rawToken.Text;

            if (!rawToken.WasFullyQuoted && TrySplitKeyValue(text, out var key, out var value))
            {
                var lowerKey = key.ToLowerInvariant();
                switch (lowerKey)
                {
                    case "type":
                    case "t":
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            diagnosticError ??= "Missing value after 'type:'.";
                        }
                        else
                        {
                            AddMultiValues(negated ? excludeTypeTokens : typeTokens, value);
                        }
                        continue;

                    case "file":
                    case "source":
                    case "f":
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            diagnosticError ??= "Missing value after 'file:'.";
                        }
                        else
                        {
                            AddMultiValues(negated ? excludeFileTokens : fileTokens, value);
                        }
                        continue;

                    case "container":
                    case "path":
                    case "c":
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            diagnosticError ??= "Missing value after 'container:'.";
                        }
                        else
                        {
                            (negated ? excludeContainerTokens : containerTokens).Add(NormalizePathToken(value));
                        }
                        continue;

                    case "pathid":
                    case "pid":
                        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPathId))
                        {
                            diagnosticError ??= $"Invalid pathid value '{value}'.";
                        }
                        else
                        {
                            (negated ? excludePathIds : pathIds).Add(parsedPathId);
                        }
                        continue;

                    case "minsize":
                    case "min":
                        if (!TryParseByteSize(value, out var parsedMin))
                        {
                            diagnosticError ??= $"Invalid minsize value '{value}'. Expected bytes or KB/MB/GB suffix.";
                        }
                        else if (negated)
                        {
                            negatedMinByteSize = negatedMinByteSize.HasValue ? Math.Min(negatedMinByteSize.Value, parsedMin) : parsedMin;
                        }
                        else
                        {
                            minByteSize = minByteSize.HasValue ? Math.Max(minByteSize.Value, parsedMin) : parsedMin;
                        }
                        continue;

                    case "maxsize":
                    case "max":
                        if (!TryParseByteSize(value, out var parsedMax))
                        {
                            diagnosticError ??= $"Invalid maxsize value '{value}'. Expected bytes or KB/MB/GB suffix.";
                        }
                        else if (negated)
                        {
                            negatedMaxByteSize = negatedMaxByteSize.HasValue ? Math.Max(negatedMaxByteSize.Value, parsedMax) : parsedMax;
                        }
                        else
                        {
                            maxByteSize = maxByteSize.HasValue ? Math.Min(maxByteSize.Value, parsedMax) : parsedMax;
                        }
                        continue;

                    case "fav":
                    case "favorite":
                    case "bookmarked":
                    case "bookmark":
                        if (!TryParseBoolToken(value, out var parsedFav))
                        {
                            diagnosticError ??= $"Invalid boolean value '{value}' for '{key}:'.";
                        }
                        else
                        {
                            var effectiveFav = negated ? !parsedFav : parsedFav;
                            if (favoritesFilter.HasValue && favoritesFilter.Value != effectiveFav)
                            {
                                hasConflictingFavorites = true;
                            }
                            else
                            {
                                favoritesFilter = effectiveFav;
                            }
                        }
                        continue;

                    case "mod":
                    case "modified":
                    case "edited":
                        if (!TryParseBoolToken(value, out var parsedMod))
                        {
                            diagnosticError ??= $"Invalid boolean value '{value}' for '{key}:'.";
                        }
                        else
                        {
                            var effectiveMod = negated ? !parsedMod : parsedMod;
                            if (modifiedFilter.HasValue && modifiedFilter.Value != effectiveMod)
                            {
                                hasConflictingModified = true;
                            }
                            else
                            {
                                modifiedFilter = effectiveMod;
                            }
                        }
                        continue;
                }
            }

            if (negated)
            {
                excludeTerms.Add(text);
            }
            else
            {
                includeTerms.Add(text);
            }
        }

        var compiledIncludeRegexes = Array.Empty<Regex>();
        var compiledExcludeRegexes = Array.Empty<Regex>();

        if (useRegex)
        {
            if (includeTerms.Count > 0)
            {
                var includeRegexList = new List<Regex>(includeTerms.Count);
                foreach (var pattern in includeTerms)
                {
                    try
                    {
                        includeRegexList.Add(CreateSafeRegex(pattern, RegexMatchTimeout));
                    }
                    catch (ArgumentException ex)
                    {
                        diagnosticError ??= $"Invalid regular expression '{pattern}': {ex.Message}";
                    }
                }

                compiledIncludeRegexes = includeRegexList.ToArray();
            }

            if (excludeTerms.Count > 0)
            {
                var excludeRegexList = new List<Regex>(excludeTerms.Count);
                foreach (var pattern in excludeTerms)
                {
                    try
                    {
                        excludeRegexList.Add(CreateSafeRegex(pattern, RegexMatchTimeout));
                    }
                    catch (ArgumentException ex)
                    {
                        diagnosticError ??= $"Invalid exclude regular expression '{pattern}': {ex.Message}";
                    }
                }

                compiledExcludeRegexes = excludeRegexList.ToArray();
            }
        }

        return new ParsedAssetFilterQuery
        {
            RawQuery = raw,
            UseRegex = useRegex,
            IncludeTerms = includeTerms,
            ExcludeTerms = excludeTerms,
            TypeTokens = typeTokens,
            ExcludeTypeTokens = excludeTypeTokens,
            FileTokens = fileTokens,
            ExcludeFileTokens = excludeFileTokens,
            ContainerTokens = containerTokens,
            ExcludeContainerTokens = excludeContainerTokens,
            PathIds = pathIds,
            ExcludePathIds = excludePathIds,
            MinByteSize = minByteSize,
            MaxByteSize = maxByteSize,
            NegatedMinByteSize = negatedMinByteSize,
            NegatedMaxByteSize = negatedMaxByteSize,
            FavoritesFilter = favoritesFilter,
            ModifiedFilter = modifiedFilter,
            HasConflictingFavoritesFilter = hasConflictingFavorites,
            HasConflictingModifiedFilter = hasConflictingModified,
            CompiledIncludeRegexes = compiledIncludeRegexes,
            CompiledExcludeRegexes = compiledExcludeRegexes,
            DiagnosticError = diagnosticError
        };
    }

    public static bool Matches(AssetAdvancedFilterSpec? spec, AssetFilterTarget item)
    {
        if (spec == null)
        {
            return true;
        }

        var parsed = spec.GetParsed();
        if (parsed.HasError)
        {
            return false;
        }

        if (parsed.HasConflictingFavoritesFilter || parsed.HasConflictingModifiedFilter)
        {
            return false;
        }

        // Favorites / bookmarks predicate
        if (spec.FavoritesOnly && !item.IsBookmarked)
        {
            return false;
        }

        if (parsed.FavoritesFilter.HasValue && item.IsBookmarked != parsed.FavoritesFilter.Value)
        {
            return false;
        }

        // Modified predicate
        if (spec.ModifiedOnly && !item.IsModified)
        {
            return false;
        }

        if (parsed.ModifiedFilter.HasValue && item.IsModified != parsed.ModifiedFilter.Value)
        {
            return false;
        }

        // Byte size bounds
        var effectiveMin = CombineMin(spec.MinByteSize, parsed.MinByteSize);
        if (effectiveMin.HasValue && item.ByteSize < effectiveMin.Value)
        {
            return false;
        }

        var effectiveMax = CombineMax(spec.MaxByteSize, parsed.MaxByteSize);
        if (effectiveMax.HasValue && item.ByteSize > effectiveMax.Value)
        {
            return false;
        }

        if (parsed.NegatedMinByteSize.HasValue && item.ByteSize >= parsed.NegatedMinByteSize.Value)
        {
            return false;
        }

        if (parsed.NegatedMaxByteSize.HasValue && item.ByteSize <= parsed.NegatedMaxByteSize.Value)
        {
            return false;
        }

        // PathID exact match (OR across specified PathIDs)
        if (parsed.PathIds.Count > 0)
        {
            var matchedPathId = false;
            for (var i = 0; i < parsed.PathIds.Count; i++)
            {
                if (item.PathId == parsed.PathIds[i])
                {
                    matchedPathId = true;
                    break;
                }
            }

            if (!matchedPathId)
            {
                return false;
            }
        }

        // Excluded PathIDs
        for (var i = 0; i < parsed.ExcludePathIds.Count; i++)
        {
            if (item.PathId == parsed.ExcludePathIds[i])
            {
                return false;
            }
        }

        var typeName = item.TypeName ?? string.Empty;

        // Structured TypeFilter
        var structuredTypes = spec.GetStructuredTypes();
        if (structuredTypes.Count > 0 && !MatchesAnyTypeToken(typeName, structuredTypes))
        {
            return false;
        }

        // Inline positive type tokens (OR across tokens)
        if (parsed.TypeTokens.Count > 0 && !MatchesAnyTypeToken(typeName, parsed.TypeTokens))
        {
            return false;
        }

        // Inline excluded type tokens
        if (parsed.ExcludeTypeTokens.Count > 0 && MatchesAnyTypeToken(typeName, parsed.ExcludeTypeTokens))
        {
            return false;
        }

        var sourceFile = item.SourceFile ?? string.Empty;

        // Structured FileFilter
        if (!string.IsNullOrWhiteSpace(spec.FileFilter)
            && !ContainsIgnoreCase(sourceFile, spec.FileFilter.Trim()))
        {
            return false;
        }

        // Inline file tokens (OR across positive tokens)
        if (parsed.FileTokens.Count > 0)
        {
            var matchedFile = false;
            for (var i = 0; i < parsed.FileTokens.Count; i++)
            {
                if (ContainsIgnoreCase(sourceFile, parsed.FileTokens[i]))
                {
                    matchedFile = true;
                    break;
                }
            }

            if (!matchedFile)
            {
                return false;
            }
        }

        // Inline excluded file tokens
        for (var i = 0; i < parsed.ExcludeFileTokens.Count; i++)
        {
            if (ContainsIgnoreCase(sourceFile, parsed.ExcludeFileTokens[i]))
            {
                return false;
            }
        }

        var container = item.Container ?? string.Empty;
        string? normalizedContainer = null;

        // Structured ContainerFilter
        if (!string.IsNullOrWhiteSpace(spec.ContainerFilter))
        {
            normalizedContainer ??= NormalizePathToken(container);
            if (!ContainsIgnoreCase(normalizedContainer, NormalizePathToken(spec.ContainerFilter.Trim())))
            {
                return false;
            }
        }

        // Inline container tokens (AND across positive tokens)
        if (parsed.ContainerTokens.Count > 0)
        {
            normalizedContainer ??= NormalizePathToken(container);
            for (var i = 0; i < parsed.ContainerTokens.Count; i++)
            {
                if (!ContainsIgnoreCase(normalizedContainer, parsed.ContainerTokens[i]))
                {
                    return false;
                }
            }
        }

        // Inline excluded container tokens
        if (parsed.ExcludeContainerTokens.Count > 0)
        {
            normalizedContainer ??= NormalizePathToken(container);
            for (var i = 0; i < parsed.ExcludeContainerTokens.Count; i++)
            {
                if (ContainsIgnoreCase(normalizedContainer, parsed.ExcludeContainerTokens[i]))
                {
                    return false;
                }
            }
        }

        // Free-text / regex include & exclude terms
        if (spec.UseRegex)
        {
            for (var i = 0; i < parsed.CompiledIncludeRegexes.Count; i++)
            {
                if (!MatchesRegexTarget(parsed.CompiledIncludeRegexes[i], item))
                {
                    return false;
                }
            }

            for (var i = 0; i < parsed.CompiledExcludeRegexes.Count; i++)
            {
                if (MatchesRegexExcludeTarget(parsed.CompiledExcludeRegexes[i], item))
                {
                    return false;
                }
            }
        }
        else
        {
            for (var i = 0; i < parsed.IncludeTerms.Count; i++)
            {
                if (!MatchesPlainIncludeTerm(parsed.IncludeTerms[i], item))
                {
                    return false;
                }
            }

            for (var i = 0; i < parsed.ExcludeTerms.Count; i++)
            {
                if (MatchesPlainExcludeTerm(parsed.ExcludeTerms[i], item))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static List<AssetFilterTarget> Filter(
        AssetAdvancedFilterSpec? spec,
        IEnumerable<AssetFilterTarget> items,
        int maxResults = int.MaxValue)
    {
        var results = new List<AssetFilterTarget>();
        if (items == null || maxResults <= 0)
        {
            return results;
        }

        if (spec != null && spec.HasError)
        {
            return results;
        }

        foreach (var item in items)
        {
            if (Matches(spec, item))
            {
                results.Add(item);
                if (results.Count >= maxResults)
                {
                    break;
                }
            }
        }

        return results;
    }

    internal static int[] FilterArena(
        AssetIndexArena arena,
        ReadOnlySpan<int> sourceIndices,
        AssetAdvancedFilterSpec spec,
        Func<int, bool>? favoritePredicate = null,
        Func<int, bool>? modifiedPredicate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        if (sourceIndices.IsEmpty)
        {
            return Array.Empty<int>();
        }

        var parsed = spec.GetParsed();
        if (parsed.HasError
            || parsed.HasConflictingFavoritesFilter
            || parsed.HasConflictingModifiedFilter)
        {
            return Array.Empty<int>();
        }

        if (spec.FavoritesOnly && parsed.FavoritesFilter == false)
        {
            return Array.Empty<int>();
        }

        if (spec.ModifiedOnly && parsed.ModifiedFilter == false)
        {
            return Array.Empty<int>();
        }

        var requiresFav = spec.FavoritesOnly || parsed.FavoritesFilter.HasValue;
        var expectedFav = spec.FavoritesOnly || parsed.FavoritesFilter == true;
        if (requiresFav && favoritePredicate == null && expectedFav)
        {
            return Array.Empty<int>();
        }

        var requiresMod = spec.ModifiedOnly || parsed.ModifiedFilter.HasValue;
        var expectedMod = spec.ModifiedOnly || parsed.ModifiedFilter == true;
        if (requiresMod && modifiedPredicate == null && expectedMod)
        {
            return Array.Empty<int>();
        }

        var effectiveMin = CombineMin(spec.MinByteSize, parsed.MinByteSize);
        var effectiveMax = CombineMax(spec.MaxByteSize, parsed.MaxByteSize);
        var negMin = parsed.NegatedMinByteSize;
        var negMax = parsed.NegatedMaxByteSize;

        if (effectiveMin.HasValue && effectiveMax.HasValue && effectiveMin.Value > effectiveMax.Value)
        {
            return Array.Empty<int>();
        }

        if (effectiveMin.HasValue && negMin.HasValue && effectiveMin.Value >= negMin.Value)
        {
            return Array.Empty<int>();
        }

        if (effectiveMax.HasValue && negMax.HasValue && effectiveMax.Value <= negMax.Value)
        {
            return Array.Empty<int>();
        }

        if (negMin.HasValue && negMax.HasValue && (negMin.Value <= negMax.Value || (negMax.Value < long.MaxValue && negMin.Value == negMax.Value + 1)))
        {
            return Array.Empty<int>();
        }

        var structuredTypes = spec.GetStructuredTypes();
        var hasFileFilter = !string.IsNullOrWhiteSpace(spec.FileFilter);
        var trimmedFileFilter = hasFileFilter ? spec.FileFilter!.Trim() : string.Empty;
        var hasContainerFilter = !string.IsNullOrWhiteSpace(spec.ContainerFilter);
        var normalizedContainerFilter = hasContainerFilter ? NormalizePathToken(spec.ContainerFilter!.Trim()) : string.Empty;

        var hasAnyArenaConstraint =
            effectiveMin.HasValue
            || effectiveMax.HasValue
            || negMin.HasValue
            || negMax.HasValue
            || parsed.PathIds.Count > 0
            || parsed.ExcludePathIds.Count > 0
            || structuredTypes.Count > 0
            || parsed.TypeTokens.Count > 0
            || parsed.ExcludeTypeTokens.Count > 0
            || hasFileFilter
            || parsed.FileTokens.Count > 0
            || parsed.ExcludeFileTokens.Count > 0
            || hasContainerFilter
            || parsed.ContainerTokens.Count > 0
            || parsed.ExcludeContainerTokens.Count > 0
            || (spec.UseRegex ? (parsed.CompiledIncludeRegexes.Count > 0 || parsed.CompiledExcludeRegexes.Count > 0) : (parsed.IncludeTerms.Count > 0 || parsed.ExcludeTerms.Count > 0));

        if (!hasAnyArenaConstraint)
        {
            var copy = sourceIndices.ToArray();
            return ApplyExternalPredicates(copy, requiresFav, expectedFav, favoritePredicate, requiresMod, expectedMod, modifiedPredicate, cancellationToken);
        }

        var arenaCount = arena.Count;
        if (arenaCount == 0)
        {
            return Array.Empty<int>();
        }

        var includePathIds = parsed.PathIds.Count > 0 ? ToUniqueArray(parsed.PathIds) : Array.Empty<long>();
        var excludePathIds = parsed.ExcludePathIds.Count > 0 ? ToUniqueArray(parsed.ExcludePathIds) : Array.Empty<long>();
        var includePathIdSet = includePathIds.Length > 4 ? new HashSet<long>(includePathIds) : null;
        var excludePathIdSet = excludePathIds.Length > 4 ? new HashSet<long>(excludePathIds) : null;

        if (includePathIds.Length > 0 && excludePathIds.Length > 0)
        {
            var remaining = 0;
            for (var i = 0; i < includePathIds.Length; i++)
            {
                if (!ContainsPathId(excludePathIds, excludePathIdSet, includePathIds[i]))
                {
                    remaining++;
                }
            }

            if (remaining == 0)
            {
                return Array.Empty<int>();
            }
        }

        var hasTypeConstraint = structuredTypes.Count > 0 || parsed.TypeTokens.Count > 0 || parsed.ExcludeTypeTokens.Count > 0;
        var hasPositiveTypeConstraint = structuredTypes.Count > 0 || parsed.TypeTokens.Count > 0;
        List<ClassIDType>? bucketTypes = null;
        if (hasPositiveTypeConstraint && CanResolveTypesToKnownBuckets(structuredTypes, parsed.TypeTokens))
        {
            bucketTypes = ResolveMatchingKnownTypes(structuredTypes, parsed.TypeTokens, parsed.ExcludeTypeTokens);
            if (bucketTypes.Count == 0)
            {
                return Array.Empty<int>();
            }
        }

        int[]? indexedCandidates = null;
        if (sourceIndices.Length == arenaCount)
        {
            if (includePathIds.Length > 0)
            {
                indexedCandidates = GatherIndicesByPathId(arena, includePathIds, excludePathIds, excludePathIdSet, cancellationToken);
                if (indexedCandidates.Length == 0)
                {
                    return Array.Empty<int>();
                }

                if (indexedCandidates.Length > 1 && !IsIdentitySequence(sourceIndices, arenaCount))
                {
                    indexedCandidates = null;
                }
            }
            else if (bucketTypes != null && bucketTypes.Count <= 16)
            {
                var gathered = GatherIndicesForClasses(arena, bucketTypes, sourceIndices.Length / 2, cancellationToken);
                if (gathered != null)
                {
                    if (gathered.Length == 0)
                    {
                        return Array.Empty<int>();
                    }

                    if (gathered.Length == 1 || IsIdentitySequence(sourceIndices, arenaCount))
                    {
                        indexedCandidates = gathered;
                    }
                }
            }
        }

        var includeContainersCount = (hasContainerFilter ? 1 : 0) + parsed.ContainerTokens.Count;
        var includeContainers = includeContainersCount > 0 ? new CompiledArenaNeedle[includeContainersCount] : Array.Empty<CompiledArenaNeedle>();
        var includeContainerDirMasks = includeContainersCount > 0 ? new bool[includeContainersCount][] : Array.Empty<bool[]>();
        var cIdx = 0;
        if (hasContainerFilter)
        {
            includeContainers[cIdx] = CompiledArenaNeedle.Create(normalizedContainerFilter);
            includeContainerDirMasks[cIdx] = arena.BuildContainerDirMatchMaskNormalized(normalizedContainerFilter.AsSpan());
            cIdx++;
        }
        for (var i = 0; i < parsed.ContainerTokens.Count; i++)
        {
            var token = parsed.ContainerTokens[i];
            includeContainers[cIdx] = CompiledArenaNeedle.Create(token);
            includeContainerDirMasks[cIdx] = arena.BuildContainerDirMatchMaskNormalized(token.AsSpan());
            cIdx++;
        }

        var excludeContainers = parsed.ExcludeContainerTokens.Count > 0 ? new CompiledArenaNeedle[parsed.ExcludeContainerTokens.Count] : Array.Empty<CompiledArenaNeedle>();
        var excludeContainerDirMasks = parsed.ExcludeContainerTokens.Count > 0 ? new bool[parsed.ExcludeContainerTokens.Count][] : Array.Empty<bool[]>();
        for (var i = 0; i < parsed.ExcludeContainerTokens.Count; i++)
        {
            var token = parsed.ExcludeContainerTokens[i];
            excludeContainers[i] = CompiledArenaNeedle.Create(token);
            excludeContainerDirMasks[i] = arena.BuildContainerDirMatchMaskNormalized(token.AsSpan());
        }

        var includeTerms = !spec.UseRegex && parsed.IncludeTerms.Count > 0 ? CompileArenaNeedles(parsed.IncludeTerms) : Array.Empty<CompiledArenaNeedle>();
        var excludeTerms = !spec.UseRegex && parsed.ExcludeTerms.Count > 0 ? CompileArenaNeedles(parsed.ExcludeTerms) : Array.Empty<CompiledArenaNeedle>();
        var includeRegexes = spec.UseRegex && parsed.CompiledIncludeRegexes.Count > 0 ? ToRegexArray(parsed.CompiledIncludeRegexes) : Array.Empty<Regex>();
        var excludeRegexes = spec.UseRegex && parsed.CompiledExcludeRegexes.Count > 0 ? ToRegexArray(parsed.CompiledExcludeRegexes) : Array.Empty<Regex>();

        var plan = new ArenaFilterPlan(
            effectiveMin,
            effectiveMax,
            negMin,
            negMax,
            includePathIds,
            includePathIdSet,
            excludePathIds,
            excludePathIdSet,
            hasTypeConstraint,
            structuredTypes,
            parsed.TypeTokens,
            parsed.ExcludeTypeTokens,
            hasFileFilter,
            trimmedFileFilter,
            parsed.FileTokens,
            parsed.ExcludeFileTokens,
            includeContainers,
            includeContainerDirMasks,
            excludeContainers,
            excludeContainerDirMasks,
            includeTerms,
            excludeTerms,
            includeRegexes,
            excludeRegexes);

        int[]? rentedSource = null;
        int[] activeSource;
        int activeCount;
        if (indexedCandidates != null)
        {
            activeSource = indexedCandidates;
            activeCount = indexedCandidates.Length;
        }
        else
        {
            activeCount = sourceIndices.Length;
            rentedSource = ArrayPool<int>.Shared.Rent(activeCount);
            sourceIndices.CopyTo(rentedSource);
            activeSource = rentedSource;
        }

        int[] pureMatches;
        try
        {
            pureMatches = ExecuteArenaFilterPlan(arena, activeSource, activeCount, plan, cancellationToken);
        }
        finally
        {
            if (rentedSource != null)
            {
                ArrayPool<int>.Shared.Return(rentedSource);
            }
        }

        return ApplyExternalPredicates(
            pureMatches,
            requiresFav,
            expectedFav,
            favoritePredicate,
            requiresMod,
            expectedMod,
            modifiedPredicate,
            cancellationToken);
    }

    private readonly struct CompiledArenaNeedle
    {
        public readonly string Original;
        public readonly byte[] UpperAsciiBytes;
        public readonly byte[] Utf8Bytes;
        public readonly bool IsAscii;
        public readonly bool CanMatchPureAscii;
        public readonly bool HasNoSeparator;

        private CompiledArenaNeedle(string original, byte[] upperAsciiBytes, byte[] utf8Bytes, bool isAscii, bool canMatchPureAscii, bool hasNoSeparator)
        {
            Original = original;
            UpperAsciiBytes = upperAsciiBytes;
            Utf8Bytes = utf8Bytes;
            IsAscii = isAscii;
            CanMatchPureAscii = canMatchPureAscii;
            HasNoSeparator = hasNoSeparator;
        }

        public static CompiledArenaNeedle Create(string original)
        {
            var isAscii = true;
            for (var i = 0; i < original.Length; i++)
            {
                if (original[i] > 0x7F)
                {
                    isAscii = false;
                    break;
                }
            }

            byte[] upperAscii = Array.Empty<byte>();
            if (isAscii)
            {
                upperAscii = new byte[original.Length];
                for (var i = 0; i < original.Length; i++)
                {
                    var c = original[i];
                    upperAscii[i] = c >= 'a' && c <= 'z' ? (byte)(c - 32) : (byte)c;
                }
            }

            var utf8 = Encoding.UTF8.GetBytes(original);
            var canMatchPureAscii = isAscii || AssetIndexArena.CanNeedleMatchPureAscii(original.AsSpan());
            var hasNoSeparator = isAscii
                ? ((ReadOnlySpan<byte>)upperAscii).IndexOfAny((byte)'/', (byte)'\\') < 0
                : original.AsSpan().IndexOfAny('/', '\\') < 0;
            return new CompiledArenaNeedle(original, upperAscii, utf8, isAscii, canMatchPureAscii, hasNoSeparator);
        }
    }

    private sealed class ArenaFilterPlan
    {
        public readonly long? EffectiveMin;
        public readonly long? EffectiveMax;
        public readonly long? NegatedMin;
        public readonly long? NegatedMax;
        public readonly long[] IncludePathIds;
        public readonly HashSet<long>? IncludePathIdSet;
        public readonly long[] ExcludePathIds;
        public readonly HashSet<long>? ExcludePathIdSet;
        public readonly bool HasTypeConstraint;
        public readonly IReadOnlyList<string> StructuredTypes;
        public readonly IReadOnlyList<string> IncludeTypeTokens;
        public readonly IReadOnlyList<string> ExcludeTypeTokens;
        public readonly bool HasFileFilter;
        public readonly string FileFilter;
        public readonly IReadOnlyList<string> IncludeFileTokens;
        public readonly IReadOnlyList<string> ExcludeFileTokens;
        public readonly CompiledArenaNeedle[] IncludeContainers;
        public readonly bool[][] IncludeContainerDirMasks;
        public readonly CompiledArenaNeedle[] ExcludeContainers;
        public readonly bool[][] ExcludeContainerDirMasks;
        public readonly CompiledArenaNeedle[] IncludeTerms;
        public readonly CompiledArenaNeedle[] ExcludeTerms;
        public readonly Regex[] IncludeRegexes;
        public readonly Regex[] ExcludeRegexes;
        public readonly bool HasRegex;

        public bool[]? OriginFileAllowedMask;
        public byte[]? TypeAllowedTable;
        public bool[][] IncludeTermOriginMasks = Array.Empty<bool[]>();
        public bool[][] ExcludeTermOriginMasks = Array.Empty<bool[]>();
        public bool[][] IncludeRegexOriginMasks = Array.Empty<bool[]>();
        public bool[][] ExcludeRegexOriginMasks = Array.Empty<bool[]>();
        public bool[][] IncludeTermTypeTables = Array.Empty<bool[]>();
        public bool[][] ExcludeTermTypeTables = Array.Empty<bool[]>();
        public bool[][] IncludeRegexTypeTables = Array.Empty<bool[]>();
        public bool[][] ExcludeRegexTypeTables = Array.Empty<bool[]>();

        public ArenaFilterPlan(
            long? effectiveMin,
            long? effectiveMax,
            long? negatedMin,
            long? negatedMax,
            long[] includePathIds,
            HashSet<long>? includePathIdSet,
            long[] excludePathIds,
            HashSet<long>? excludePathIdSet,
            bool hasTypeConstraint,
            IReadOnlyList<string> structuredTypes,
            IReadOnlyList<string> includeTypeTokens,
            IReadOnlyList<string> excludeTypeTokens,
            bool hasFileFilter,
            string fileFilter,
            IReadOnlyList<string> includeFileTokens,
            IReadOnlyList<string> excludeFileTokens,
            CompiledArenaNeedle[] includeContainers,
            bool[][] includeContainerDirMasks,
            CompiledArenaNeedle[] excludeContainers,
            bool[][] excludeContainerDirMasks,
            CompiledArenaNeedle[] includeTerms,
            CompiledArenaNeedle[] excludeTerms,
            Regex[] includeRegexes,
            Regex[] excludeRegexes)
        {
            EffectiveMin = effectiveMin;
            EffectiveMax = effectiveMax;
            NegatedMin = negatedMin;
            NegatedMax = negatedMax;
            IncludePathIds = includePathIds;
            IncludePathIdSet = includePathIdSet;
            ExcludePathIds = excludePathIds;
            ExcludePathIdSet = excludePathIdSet;
            HasTypeConstraint = hasTypeConstraint;
            StructuredTypes = structuredTypes;
            IncludeTypeTokens = includeTypeTokens;
            ExcludeTypeTokens = excludeTypeTokens;
            HasFileFilter = hasFileFilter;
            FileFilter = fileFilter;
            IncludeFileTokens = includeFileTokens;
            ExcludeFileTokens = excludeFileTokens;
            IncludeContainers = includeContainers;
            IncludeContainerDirMasks = includeContainerDirMasks;
            ExcludeContainers = excludeContainers;
            ExcludeContainerDirMasks = excludeContainerDirMasks;
            IncludeTerms = includeTerms;
            ExcludeTerms = excludeTerms;
            IncludeRegexes = includeRegexes;
            ExcludeRegexes = excludeRegexes;
            HasRegex = includeRegexes.Length > 0 || excludeRegexes.Length > 0;
        }

        public void PrepareMasks(in AssetIndexArena.ArenaReadView view)
        {
            var originCount = view.OriginCount;
            var maskLen = originCount + 1;

            if (HasFileFilter || IncludeFileTokens.Count > 0 || ExcludeFileTokens.Count > 0)
            {
                var fileMask = new bool[maskLen];
                for (var originId = 1; originId <= originCount; originId++)
                {
                    var sf = view.GetOriginById(originId).SerializedFileName;
                    var allowed = true;

                    if (HasFileFilter && !ContainsIgnoreCase(sf, FileFilter))
                    {
                        allowed = false;
                    }

                    if (allowed && IncludeFileTokens.Count > 0)
                    {
                        allowed = false;
                        for (var i = 0; i < IncludeFileTokens.Count; i++)
                        {
                            if (ContainsIgnoreCase(sf, IncludeFileTokens[i]))
                            {
                                allowed = true;
                                break;
                            }
                        }
                    }

                    if (allowed)
                    {
                        for (var i = 0; i < ExcludeFileTokens.Count; i++)
                        {
                            if (ContainsIgnoreCase(sf, ExcludeFileTokens[i]))
                            {
                                allowed = false;
                                break;
                            }
                        }
                    }

                    fileMask[originId] = allowed;
                }

                OriginFileAllowedMask = fileMask;
            }

            if (HasTypeConstraint)
            {
                var table = new byte[TypeMaskTableSize];
                for (var i = 0; i < KnownClassTypes.Length; i++)
                {
                    var (classType, typeName) = KnownClassTypes[i];
                    var id = (int)classType;
                    if ((uint)id < TypeMaskTableSize)
                    {
                        table[id] = EvaluateTypeAllowed(typeName) ? (byte)1 : (byte)2;
                    }
                }

                TypeAllowedTable = table;
            }

            if (IncludeTerms.Length > 0)
            {
                IncludeTermOriginMasks = new bool[IncludeTerms.Length][];
                IncludeTermTypeTables = new bool[IncludeTerms.Length][];
                for (var t = 0; t < IncludeTerms.Length; t++)
                {
                    var needle = IncludeTerms[t].Original;
                    var oMask = new bool[maskLen];
                    for (var originId = 1; originId <= originCount; originId++)
                    {
                        oMask[originId] = ContainsIgnoreCase(view.GetOriginById(originId).SerializedFileName, needle);
                    }
                    IncludeTermOriginMasks[t] = oMask;

                    var tMask = new bool[TypeMaskTableSize];
                    for (var k = 0; k < KnownClassTypes.Length; k++)
                    {
                        var (classType, typeName) = KnownClassTypes[k];
                        var id = (int)classType;
                        if ((uint)id < TypeMaskTableSize && ContainsIgnoreCase(typeName, needle))
                        {
                            tMask[id] = true;
                        }
                    }
                    IncludeTermTypeTables[t] = tMask;
                }
            }

            if (ExcludeTerms.Length > 0)
            {
                ExcludeTermOriginMasks = new bool[ExcludeTerms.Length][];
                ExcludeTermTypeTables = new bool[ExcludeTerms.Length][];
                for (var t = 0; t < ExcludeTerms.Length; t++)
                {
                    var needle = ExcludeTerms[t].Original;
                    var oMask = new bool[maskLen];
                    for (var originId = 1; originId <= originCount; originId++)
                    {
                        oMask[originId] = ContainsIgnoreCase(view.GetOriginById(originId).SerializedFileName, needle);
                    }
                    ExcludeTermOriginMasks[t] = oMask;

                    var tMask = new bool[TypeMaskTableSize];
                    for (var k = 0; k < KnownClassTypes.Length; k++)
                    {
                        var (classType, typeName) = KnownClassTypes[k];
                        var id = (int)classType;
                        if ((uint)id < TypeMaskTableSize && ContainsIgnoreCase(typeName, needle))
                        {
                            tMask[id] = true;
                        }
                    }
                    ExcludeTermTypeTables[t] = tMask;
                }
            }

            if (IncludeRegexes.Length > 0)
            {
                IncludeRegexOriginMasks = new bool[IncludeRegexes.Length][];
                IncludeRegexTypeTables = new bool[IncludeRegexes.Length][];
                for (var r = 0; r < IncludeRegexes.Length; r++)
                {
                    var rx = IncludeRegexes[r];
                    var oMask = new bool[maskLen];
                    for (var originId = 1; originId <= originCount; originId++)
                    {
                        var sf = view.GetOriginById(originId).SerializedFileName;
                        oMask[originId] = !string.IsNullOrEmpty(sf) && IsRegexMatchIncludeSafe(rx, sf);
                    }
                    IncludeRegexOriginMasks[r] = oMask;

                    var tMask = new bool[TypeMaskTableSize];
                    for (var k = 0; k < KnownClassTypes.Length; k++)
                    {
                        var (classType, typeName) = KnownClassTypes[k];
                        var id = (int)classType;
                        if ((uint)id < TypeMaskTableSize && !string.IsNullOrEmpty(typeName) && IsRegexMatchIncludeSafe(rx, typeName))
                        {
                            tMask[id] = true;
                        }
                    }
                    IncludeRegexTypeTables[r] = tMask;
                }
            }

            if (ExcludeRegexes.Length > 0)
            {
                ExcludeRegexOriginMasks = new bool[ExcludeRegexes.Length][];
                ExcludeRegexTypeTables = new bool[ExcludeRegexes.Length][];
                for (var r = 0; r < ExcludeRegexes.Length; r++)
                {
                    var rx = ExcludeRegexes[r];
                    var oMask = new bool[maskLen];
                    for (var originId = 1; originId <= originCount; originId++)
                    {
                        var sf = view.GetOriginById(originId).SerializedFileName;
                        oMask[originId] = !string.IsNullOrEmpty(sf) && IsRegexMatchExcludeFailClosed(rx, sf);
                    }
                    ExcludeRegexOriginMasks[r] = oMask;

                    var tMask = new bool[TypeMaskTableSize];
                    for (var k = 0; k < KnownClassTypes.Length; k++)
                    {
                        var (classType, typeName) = KnownClassTypes[k];
                        var id = (int)classType;
                        if ((uint)id < TypeMaskTableSize && !string.IsNullOrEmpty(typeName) && IsRegexMatchExcludeFailClosed(rx, typeName))
                        {
                            tMask[id] = true;
                        }
                    }
                    ExcludeRegexTypeTables[r] = tMask;
                }
            }
        }

        public bool EvaluateTypeAllowed(string typeName)
        {
            if (StructuredTypes.Count > 0 && !MatchesAnyTypeToken(typeName, StructuredTypes))
            {
                return false;
            }

            if (IncludeTypeTokens.Count > 0 && !MatchesAnyTypeToken(typeName, IncludeTypeTokens))
            {
                return false;
            }

            if (ExcludeTypeTokens.Count > 0 && MatchesAnyTypeToken(typeName, ExcludeTypeTokens))
            {
                return false;
            }

            return true;
        }
    }

    private static int[] ExecuteArenaFilterPlan(
        AssetIndexArena arena,
        int[] sourceIndices,
        int sourceCount,
        ArenaFilterPlan plan,
        CancellationToken cancellationToken)
    {
        if (sourceCount <= 0)
        {
            return Array.Empty<int>();
        }

        int[] result = Array.Empty<int>();
        arena.ExecuteReadLocked((Source: sourceIndices, Count: sourceCount, Plan: plan, Token: cancellationToken), (view, state) =>
        {
            state.Token.ThrowIfCancellationRequested();
            state.Plan.PrepareMasks(in view);

            if (state.Count < ParallelFilterThreshold)
            {
                var matches = new List<int>(Math.Min(state.Count, 256));
                EvaluateArenaChunk(in view, state.Source, 0, state.Count, state.Plan, matches, state.Token);
                result = matches.Count == 0 ? Array.Empty<int>() : matches.ToArray();
                return;
            }

            var chunkCount = (state.Count + ParallelChunkSize - 1) / ParallelChunkSize;
            var chunkResults = new int[chunkCount][];
            var capturedView = view;

            var dop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.LatencySensitive,
                WorkloadPriority.Interactive,
                chunkCount);

            if (dop <= 1)
            {
                using var workerState = state.Plan.HasRegex ? new WorkerRegexState(state.Plan) : null;
                for (var chunkIdx = 0; chunkIdx < chunkCount; chunkIdx++)
                {
                    var start = chunkIdx * ParallelChunkSize;
                    var end = Math.Min(state.Count, start + ParallelChunkSize);
                    var localMatches = workerState != null ? workerState.Matches : new List<int>();
                    localMatches.Clear();
                    EvaluateArenaChunk(in capturedView, state.Source, start, end, state.Plan, localMatches, state.Token, workerState);
                    chunkResults[chunkIdx] = localMatches.Count == 0 ? Array.Empty<int>() : localMatches.ToArray();
                }
            }
            else
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = dop,
                    CancellationToken = state.Token
                };

                Parallel.For<WorkerRegexState?>(
                    0,
                    chunkCount,
                    parallelOptions,
                    () => state.Plan.HasRegex ? new WorkerRegexState(state.Plan) : null,
                    (chunkIdx, _, workerState) =>
                    {
                        var start = chunkIdx * ParallelChunkSize;
                        var end = Math.Min(state.Count, start + ParallelChunkSize);
                        var localMatches = workerState != null ? workerState.Matches : new List<int>();
                        localMatches.Clear();
                        EvaluateArenaChunk(in capturedView, state.Source, start, end, state.Plan, localMatches, state.Token, workerState);
                        chunkResults[chunkIdx] = localMatches.Count == 0 ? Array.Empty<int>() : localMatches.ToArray();
                        return workerState;
                    },
                    workerState => workerState?.Dispose());
            }

            var totalMatches = 0;
            for (var c = 0; c < chunkCount; c++)
            {
                totalMatches += chunkResults[c].Length;
            }

            if (totalMatches == 0)
            {
                result = Array.Empty<int>();
                return;
            }

            var merged = new int[totalMatches];
            var offset = 0;
            for (var c = 0; c < chunkCount; c++)
            {
                var chunk = chunkResults[c];
                if (chunk.Length > 0)
                {
                    Array.Copy(chunk, 0, merged, offset, chunk.Length);
                    offset += chunk.Length;
                }
            }

            result = merged;
        });

        return result;
    }

    private static Regex[] CloneRegexesForWorker(Regex[] source)
    {
        if (source.Length == 0)
        {
            return Array.Empty<Regex>();
        }

        var cloned = new Regex[source.Length];
        for (var i = 0; i < source.Length; i++)
        {
            var rx = source[i];
            cloned[i] = new Regex(rx.ToString(), rx.Options, rx.MatchTimeout);
        }

        return cloned;
    }

    private sealed class WorkerRegexState : IDisposable
    {
        public readonly ArenaUtf8CharScratch Scratch = new();
        public readonly List<int> Matches = new();
        public readonly Regex[] IncludeRegexes;
        public readonly Regex[] ExcludeRegexes;

        public WorkerRegexState(ArenaFilterPlan plan)
        {
            IncludeRegexes = CloneRegexesForWorker(plan.IncludeRegexes);
            ExcludeRegexes = CloneRegexesForWorker(plan.ExcludeRegexes);
        }

        public void Dispose() => Scratch.Dispose();
    }

    private static void EvaluateArenaChunk(
        in AssetIndexArena.ArenaReadView view,
        int[] sourceIndices,
        int start,
        int end,
        ArenaFilterPlan plan,
        List<int> output,
        CancellationToken cancellationToken,
        WorkerRegexState? workerState = null)
    {
        var arenaCount = view.Count;
        var checkMask = plan.HasRegex ? 0xFF : 0x7FF;
        var originFileMask = plan.OriginFileAllowedMask;
        var typeAllowedTable = plan.TypeAllowedTable;
        var effectiveMin = plan.EffectiveMin;
        var effectiveMax = plan.EffectiveMax;
        var negMin = plan.NegatedMin;
        var negMax = plan.NegatedMax;
        var includePathIds = plan.IncludePathIds;
        var includePathIdSet = plan.IncludePathIdSet;
        var excludePathIds = plan.ExcludePathIds;
        var excludePathIdSet = plan.ExcludePathIdSet;
        var includeContainers = plan.IncludeContainers;
        var includeContainerDirMasks = plan.IncludeContainerDirMasks;
        var excludeContainers = plan.ExcludeContainers;
        var excludeContainerDirMasks = plan.ExcludeContainerDirMasks;
        var includeTerms = plan.IncludeTerms;
        var excludeTerms = plan.ExcludeTerms;
        var includeRegexes = workerState != null ? workerState.IncludeRegexes : plan.IncludeRegexes;
        var excludeRegexes = workerState != null ? workerState.ExcludeRegexes : plan.ExcludeRegexes;

        Span<char> pathIdBuf = stackalloc char[32];
        var ownsScratch = plan.HasRegex && workerState == null;
        ArenaUtf8CharScratch? regexScratch = workerState != null ? workerState.Scratch : (ownsScratch ? new ArenaUtf8CharScratch() : null);
        try
        {
            for (var i = start; i < end; i++)
        {
            if (((i - start) & checkMask) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var arenaIndex = sourceIndices[i];
            if ((uint)arenaIndex >= (uint)arenaCount)
            {
                continue;
            }

            if (effectiveMin.HasValue || effectiveMax.HasValue || negMin.HasValue || negMax.HasValue)
            {
                var byteSize = view.GetByteSize(arenaIndex);
                if (effectiveMin.HasValue && byteSize < effectiveMin.Value)
                {
                    continue;
                }
                if (effectiveMax.HasValue && byteSize > effectiveMax.Value)
                {
                    continue;
                }
                if (negMin.HasValue && byteSize >= negMin.Value)
                {
                    continue;
                }
                if (negMax.HasValue && byteSize <= negMax.Value)
                {
                    continue;
                }
            }

            var pathId = 0L;
            var pathIdLoaded = false;
            if (includePathIds.Length > 0 || excludePathIds.Length > 0)
            {
                pathId = view.GetPathId(arenaIndex);
                pathIdLoaded = true;
                if (includePathIds.Length > 0 && !ContainsPathId(includePathIds, includePathIdSet, pathId))
                {
                    continue;
                }
                if (excludePathIds.Length > 0 && ContainsPathId(excludePathIds, excludePathIdSet, pathId))
                {
                    continue;
                }
            }

            var assetType = view.GetType(arenaIndex);
            var typeIdInt = (int)assetType;
            if (typeAllowedTable != null)
            {
                if ((uint)typeIdInt < TypeMaskTableSize && typeAllowedTable[typeIdInt] != 0)
                {
                    if (typeAllowedTable[typeIdInt] == 2)
                    {
                        continue;
                    }
                }
                else if (!plan.EvaluateTypeAllowed(AssetItem.GetCachedTypeString(assetType)))
                {
                    continue;
                }
            }

            var originId = view.GetOriginId(arenaIndex);
            if (originFileMask != null && (uint)originId < (uint)originFileMask.Length && !originFileMask[originId])
            {
                continue;
            }

            if (includeContainers.Length > 0 || excludeContainers.Length > 0)
            {
                var dirId = view.GetContainerDirId(arenaIndex);
                var rejected = false;
                for (var c = 0; c < includeContainers.Length; c++)
                {
                    var mask = includeContainerDirMasks[c];
                    if ((uint)dirId < (uint)mask.Length && mask[dirId])
                    {
                        continue;
                    }

                    ref readonly var needle = ref includeContainers[c];
                    if (!view.ContainerContainsPathNormalizedOrdinalIgnoreCase(arenaIndex, mask, needle.UpperAsciiBytes, needle.Original.AsSpan(), needle.IsAscii, needle.CanMatchPureAscii, needle.HasNoSeparator))
                    {
                        rejected = true;
                        break;
                    }
                }

                if (rejected)
                {
                    continue;
                }

                for (var c = 0; c < excludeContainers.Length; c++)
                {
                    var mask = excludeContainerDirMasks[c];
                    if ((uint)dirId < (uint)mask.Length && mask[dirId])
                    {
                        rejected = true;
                        break;
                    }

                    ref readonly var needle = ref excludeContainers[c];
                    if (view.ContainerContainsPathNormalizedOrdinalIgnoreCase(arenaIndex, mask, needle.UpperAsciiBytes, needle.Original.AsSpan(), needle.IsAscii, needle.CanMatchPureAscii, needle.HasNoSeparator))
                    {
                        rejected = true;
                        break;
                    }
                }

                if (rejected)
                {
                    continue;
                }
            }

            var pathIdLen = -1;
            if (includeTerms.Length > 0)
            {
                var matchedAll = true;
                for (var t = 0; t < includeTerms.Length; t++)
                {
                    if ((uint)originId < (uint)plan.IncludeTermOriginMasks[t].Length && plan.IncludeTermOriginMasks[t][originId])
                    {
                        continue;
                    }

                    var tMask = plan.IncludeTermTypeTables[t];
                    if ((uint)typeIdInt < TypeMaskTableSize)
                    {
                        if (tMask[typeIdInt])
                        {
                            continue;
                        }
                    }
                    else if (ContainsIgnoreCase(AssetItem.GetCachedTypeString(assetType), includeTerms[t].Original))
                    {
                        continue;
                    }

                    ref readonly var term = ref includeTerms[t];
                    if (view.NameContainsOrdinalIgnoreCase(arenaIndex, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii, term.CanMatchPureAscii))
                    {
                        continue;
                    }

                    if (view.ContainerContainsOrdinalIgnoreCase(arenaIndex, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii, term.CanMatchPureAscii))
                    {
                        continue;
                    }

                    if (view.UniqueIdContainsOrdinalIgnoreCase(arenaIndex, term.Utf8Bytes))
                    {
                        continue;
                    }

                    if (term.CanMatchPureAscii)
                    {
                        if (!pathIdLoaded)
                        {
                            pathId = view.GetPathId(arenaIndex);
                            pathIdLoaded = true;
                        }

                        if (pathId != 0)
                        {
                            if (pathIdLen < 0)
                            {
                                pathId.TryFormat(pathIdBuf, out pathIdLen, default, CultureInfo.InvariantCulture);
                            }

                            if (pathIdLen > 0 && pathIdBuf.Slice(0, pathIdLen).Contains(term.Original.AsSpan(), StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                        }
                    }

                    matchedAll = false;
                    break;
                }

                if (!matchedAll)
                {
                    continue;
                }
            }

            if (excludeTerms.Length > 0)
            {
                var excluded = false;
                for (var t = 0; t < excludeTerms.Length; t++)
                {
                    if ((uint)originId < (uint)plan.ExcludeTermOriginMasks[t].Length && plan.ExcludeTermOriginMasks[t][originId])
                    {
                        excluded = true;
                        break;
                    }

                    var tMask = plan.ExcludeTermTypeTables[t];
                    if ((uint)typeIdInt < TypeMaskTableSize)
                    {
                        if (tMask[typeIdInt])
                        {
                            excluded = true;
                            break;
                        }
                    }
                    else if (ContainsIgnoreCase(AssetItem.GetCachedTypeString(assetType), excludeTerms[t].Original))
                    {
                        excluded = true;
                        break;
                    }

                    ref readonly var term = ref excludeTerms[t];
                    if (view.NameContainsOrdinalIgnoreCase(arenaIndex, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii, term.CanMatchPureAscii)
                        || view.ContainerContainsOrdinalIgnoreCase(arenaIndex, term.UpperAsciiBytes, term.Original.AsSpan(), term.IsAscii, term.CanMatchPureAscii)
                        || view.UniqueIdContainsOrdinalIgnoreCase(arenaIndex, term.Utf8Bytes))
                    {
                        excluded = true;
                        break;
                    }

                    if (term.CanMatchPureAscii)
                    {
                        if (!pathIdLoaded)
                        {
                            pathId = view.GetPathId(arenaIndex);
                            pathIdLoaded = true;
                        }

                        if (pathId != 0)
                        {
                            if (pathIdLen < 0)
                            {
                                pathId.TryFormat(pathIdBuf, out pathIdLen, default, CultureInfo.InvariantCulture);
                            }

                            if (pathIdLen > 0 && pathIdBuf.Slice(0, pathIdLen).Contains(term.Original.AsSpan(), StringComparison.OrdinalIgnoreCase))
                            {
                                excluded = true;
                                break;
                            }
                        }
                    }
                }

                if (excluded)
                {
                    continue;
                }
            }

            if (plan.HasRegex)
            {
                var scratch = regexScratch!;
                scratch.BeginRow();

                var matchedAll = true;
                for (var r = 0; r < includeRegexes.Length; r++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((uint)originId < (uint)plan.IncludeRegexOriginMasks[r].Length && plan.IncludeRegexOriginMasks[r][originId])
                    {
                        continue;
                    }

                    var tMask = plan.IncludeRegexTypeTables[r];
                    if ((uint)typeIdInt < TypeMaskTableSize)
                    {
                        if (tMask[typeIdInt])
                        {
                            continue;
                        }
                    }
                    else
                    {
                        var typeName = AssetItem.GetCachedTypeString(assetType);
                        if (!string.IsNullOrEmpty(typeName) && IsRegexMatchIncludeSafe(includeRegexes[r], typeName))
                        {
                            continue;
                        }
                    }

                    var rx = includeRegexes[r];
                    var nameSpan = scratch.GetNameSpan(in view, arenaIndex);
                    if (!nameSpan.IsEmpty && IsRegexMatchIncludeSafe(rx, nameSpan))
                    {
                        continue;
                    }

                    var containerSpan = scratch.GetContainerSpan(in view, arenaIndex);
                    if (!containerSpan.IsEmpty && IsRegexMatchIncludeSafe(rx, containerSpan))
                    {
                        continue;
                    }

                    if (!pathIdLoaded)
                    {
                        pathId = view.GetPathId(arenaIndex);
                        pathIdLoaded = true;
                    }

                    if (pathId != 0)
                    {
                        if (pathIdLen < 0)
                        {
                            pathId.TryFormat(pathIdBuf, out pathIdLen, default, CultureInfo.InvariantCulture);
                        }

                        if (pathIdLen > 0 && IsRegexMatchIncludeSafe(rx, pathIdBuf.Slice(0, pathIdLen)))
                        {
                            continue;
                        }
                    }

                    var uidSpan = scratch.GetUniqueIdSpan(in view, arenaIndex);
                    if (!uidSpan.IsEmpty && IsRegexMatchIncludeSafe(rx, uidSpan))
                    {
                        continue;
                    }

                    matchedAll = false;
                    break;
                }

                if (!matchedAll)
                {
                    continue;
                }

                var excluded = false;
                for (var r = 0; r < excludeRegexes.Length; r++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((uint)originId < (uint)plan.ExcludeRegexOriginMasks[r].Length && plan.ExcludeRegexOriginMasks[r][originId])
                    {
                        excluded = true;
                        break;
                    }

                    var tMask = plan.ExcludeRegexTypeTables[r];
                    if ((uint)typeIdInt < TypeMaskTableSize)
                    {
                        if (tMask[typeIdInt])
                        {
                            excluded = true;
                            break;
                        }
                    }
                    else
                    {
                        var typeName = AssetItem.GetCachedTypeString(assetType);
                        if (!string.IsNullOrEmpty(typeName) && IsRegexMatchExcludeFailClosed(excludeRegexes[r], typeName))
                        {
                            excluded = true;
                            break;
                        }
                    }

                    var rx = excludeRegexes[r];
                    var nameSpan = scratch.GetNameSpan(in view, arenaIndex);
                    if (!nameSpan.IsEmpty && IsRegexMatchExcludeFailClosed(rx, nameSpan))
                    {
                        excluded = true;
                        break;
                    }

                    var containerSpan = scratch.GetContainerSpan(in view, arenaIndex);
                    if (!containerSpan.IsEmpty && IsRegexMatchExcludeFailClosed(rx, containerSpan))
                    {
                        excluded = true;
                        break;
                    }

                    if (!pathIdLoaded)
                    {
                        pathId = view.GetPathId(arenaIndex);
                        pathIdLoaded = true;
                    }

                    if (pathId != 0)
                    {
                        if (pathIdLen < 0)
                        {
                            pathId.TryFormat(pathIdBuf, out pathIdLen, default, CultureInfo.InvariantCulture);
                        }

                        if (pathIdLen > 0 && IsRegexMatchExcludeFailClosed(rx, pathIdBuf.Slice(0, pathIdLen)))
                        {
                            excluded = true;
                            break;
                        }
                    }

                    var uidSpan = scratch.GetUniqueIdSpan(in view, arenaIndex);
                    if (!uidSpan.IsEmpty && IsRegexMatchExcludeFailClosed(rx, uidSpan))
                    {
                        excluded = true;
                        break;
                    }
                }

                if (excluded)
                {
                    continue;
                }
            }

            output.Add(arenaIndex);
        }
        }
        finally
        {
            if (ownsScratch)
            {
                regexScratch?.Dispose();
            }
        }
    }

    private sealed class ArenaUtf8CharScratch : IDisposable
    {
        private byte[]? _byteBuf;
        private char[]? _nameChars;
        private int _nameLen = -1;
        private char[]? _containerChars;
        private int _containerLen = -1;
        private string? _cachedContainerFallback;
        private byte[]? _dirBytes;
        private int _cachedDirId = -1;
        private int _cachedDirLen;
        private char[]? _uidChars;
        private int _uidLen = -1;
        private string? _cachedCustomUid;

        public void BeginRow()
        {
            _nameLen = -1;
            _containerLen = -1;
            _cachedContainerFallback = null;
            _uidLen = -1;
            _cachedCustomUid = null;
        }

        public ReadOnlySpan<char> GetNameSpan(in AssetIndexArena.ArenaReadView view, int arenaIndex)
        {
            if (_nameLen >= 0)
            {
                return _nameLen == 0 ? ReadOnlySpan<char>.Empty : _nameChars.AsSpan(0, _nameLen);
            }

            var utf8 = view.GetNameUtf8(arenaIndex);
            if (utf8.IsEmpty)
            {
                _nameLen = 0;
                return ReadOnlySpan<char>.Empty;
            }

            var requiredChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
            EnsureCharBuffer(ref _nameChars, requiredChars, 256);

            _nameLen = Encoding.UTF8.GetChars(utf8, _nameChars);
            return _nameChars.AsSpan(0, _nameLen);
        }

        public ReadOnlySpan<char> GetContainerSpan(in AssetIndexArena.ArenaReadView view, int arenaIndex)
        {
            if (_containerLen >= 0)
            {
                if (_cachedContainerFallback != null)
                {
                    return _cachedContainerFallback.AsSpan();
                }

                return _containerLen == 0 ? ReadOnlySpan<char>.Empty : _containerChars.AsSpan(0, _containerLen);
            }

            var dirId = view.GetContainerDirId(arenaIndex);
            var leafUtf8 = view.GetContainerLeafUtf8(arenaIndex);
            int dirLen;
            if (dirId <= 0)
            {
                dirLen = 0;
            }
            else if (dirId == _cachedDirId)
            {
                dirLen = _cachedDirLen;
            }
            else
            {
                dirLen = view.GetContainerDirUtf8Length(dirId);
                if (dirLen > 0)
                {
                    EnsureByteBuffer(ref _dirBytes, dirLen, 256);
                    var copied = view.CopyContainerDirUtf8(dirId, _dirBytes.AsSpan(0, dirLen));
                    if (copied != dirLen)
                    {
                        _cachedDirId = -1;
                        _cachedContainerFallback = view.GetContainer(arenaIndex);
                        _containerLen = _cachedContainerFallback.Length;
                        return _cachedContainerFallback.AsSpan();
                    }
                }

                _cachedDirId = dirId;
                _cachedDirLen = dirLen;
            }

            var totalBytes = checked(dirLen + leafUtf8.Length);
            if (totalBytes == 0)
            {
                _containerLen = 0;
                return ReadOnlySpan<char>.Empty;
            }

            ReadOnlySpan<byte> combinedUtf8;
            if (dirLen == 0)
            {
                combinedUtf8 = leafUtf8;
            }
            else if (leafUtf8.IsEmpty)
            {
                combinedUtf8 = _dirBytes.AsSpan(0, dirLen);
            }
            else
            {
                EnsureByteBuffer(ref _byteBuf, totalBytes, 512);
                _dirBytes.AsSpan(0, dirLen).CopyTo(_byteBuf.AsSpan(0, dirLen));
                leafUtf8.CopyTo(_byteBuf.AsSpan(dirLen, leafUtf8.Length));
                combinedUtf8 = _byteBuf.AsSpan(0, totalBytes);
            }

            var requiredChars = Encoding.UTF8.GetMaxCharCount(combinedUtf8.Length);
            EnsureCharBuffer(ref _containerChars, requiredChars, 512);

            _containerLen = Encoding.UTF8.GetChars(combinedUtf8, _containerChars);
            return _containerChars.AsSpan(0, _containerLen);
        }

        public ReadOnlySpan<char> GetUniqueIdSpan(in AssetIndexArena.ArenaReadView view, int arenaIndex)
        {
            if (_uidLen >= 0)
            {
                if (_cachedCustomUid != null)
                {
                    return _cachedCustomUid.AsSpan();
                }

                return _uidLen == 0 ? ReadOnlySpan<char>.Empty : _uidChars.AsSpan(0, _uidLen);
            }

            if (view.TryGetCustomUniqueId(arenaIndex, out var customUid))
            {
                _cachedCustomUid = customUid ?? string.Empty;
                _uidLen = _cachedCustomUid.Length;
                return _cachedCustomUid.AsSpan();
            }

            var capacity = Math.Max(256, _byteBuf?.Length ?? 0);
            int utf8Len;
            while (true)
            {
                EnsureByteBuffer(ref _byteBuf, capacity, 256);
                if (view.TryFormatUniqueIdUtf8(arenaIndex, _byteBuf, out utf8Len))
                {
                    break;
                }

                capacity = checked(_byteBuf!.Length * 2);
            }

            if (utf8Len == 0)
            {
                _uidLen = 0;
                return ReadOnlySpan<char>.Empty;
            }

            var requiredChars = Encoding.UTF8.GetMaxCharCount(utf8Len);
            EnsureCharBuffer(ref _uidChars, requiredChars, 256);

            _uidLen = Encoding.UTF8.GetChars(_byteBuf.AsSpan(0, utf8Len), _uidChars);
            return _uidChars.AsSpan(0, _uidLen);
        }

        private static void EnsureByteBuffer(ref byte[]? buffer, int required, int minimum)
        {
            if (buffer == null || buffer.Length < required)
            {
                var rented = ArrayPool<byte>.Shared.Rent(Math.Max(minimum, required));
                var old = buffer;
                buffer = rented;
                if (old != null)
                {
                    ArrayPool<byte>.Shared.Return(old);
                }
            }
        }

        private static void EnsureCharBuffer(ref char[]? buffer, int required, int minimum)
        {
            if (buffer == null || buffer.Length < required)
            {
                var rented = ArrayPool<char>.Shared.Rent(Math.Max(minimum, required));
                var old = buffer;
                buffer = rented;
                if (old != null)
                {
                    ArrayPool<char>.Shared.Return(old);
                }
            }
        }

        public void Dispose()
        {
            if (_byteBuf != null)
            {
                ArrayPool<byte>.Shared.Return(_byteBuf);
                _byteBuf = null;
            }
            if (_dirBytes != null)
            {
                ArrayPool<byte>.Shared.Return(_dirBytes);
                _dirBytes = null;
            }
            if (_nameChars != null)
            {
                ArrayPool<char>.Shared.Return(_nameChars);
                _nameChars = null;
            }
            if (_containerChars != null)
            {
                ArrayPool<char>.Shared.Return(_containerChars);
                _containerChars = null;
            }
            if (_uidChars != null)
            {
                ArrayPool<char>.Shared.Return(_uidChars);
                _uidChars = null;
            }
        }
    }

    private static bool IsRegexMatchIncludeSafe(Regex regex, ReadOnlySpan<char> input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsRegexMatchExcludeFailClosed(Regex regex, ReadOnlySpan<char> input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static int[] ApplyExternalPredicates(
        int[] candidates,
        bool requiresFav,
        bool expectedFav,
        Func<int, bool>? favoritePredicate,
        bool requiresMod,
        bool expectedMod,
        Func<int, bool>? modifiedPredicate,
        CancellationToken cancellationToken)
    {
        if (candidates.Length == 0 || (!requiresFav && !requiresMod))
        {
            return candidates;
        }

        var write = 0;
        for (var i = 0; i < candidates.Length; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var idx = candidates[i];
            if (requiresFav)
            {
                var isFav = favoritePredicate != null && favoritePredicate(idx);
                if (isFav != expectedFav)
                {
                    continue;
                }
            }

            if (requiresMod)
            {
                var isMod = modifiedPredicate != null && modifiedPredicate(idx);
                if (isMod != expectedMod)
                {
                    continue;
                }
            }

            candidates[write++] = idx;
        }

        if (write == candidates.Length)
        {
            return candidates;
        }

        if (write == 0)
        {
            return Array.Empty<int>();
        }

        var trimmed = new int[write];
        Array.Copy(candidates, trimmed, write);
        return trimmed;
    }

    private static bool IsIdentitySequence(ReadOnlySpan<int> indices, int expectedCount)
    {
        if (indices.Length != expectedCount)
        {
            return false;
        }

        if (expectedCount == 0)
        {
            return true;
        }

        if (indices[0] != 0 || indices[expectedCount - 1] != expectedCount - 1)
        {
            return false;
        }

        for (var i = 1; i < expectedCount - 1; i++)
        {
            if (indices[i] != i)
            {
                return false;
            }
        }

        return true;
    }

    private static int[] GatherIndicesByPathId(
        AssetIndexArena arena,
        long[] includePathIds,
        long[] excludePathIds,
        HashSet<long>? excludePathIdSet,
        CancellationToken cancellationToken)
    {
        if (includePathIds.Length == 1)
        {
            var pid = includePathIds[0];
            return ContainsPathId(excludePathIds, excludePathIdSet, pid)
                ? Array.Empty<int>()
                : arena.GetIndicesByPathIdSnapshot(pid);
        }

        var collected = new List<int>();
        for (var i = 0; i < includePathIds.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pid = includePathIds[i];
            if (ContainsPathId(excludePathIds, excludePathIdSet, pid))
            {
                continue;
            }

            var bucket = arena.GetIndicesByPathIdSnapshot(pid);
            for (var b = 0; b < bucket.Length; b++)
            {
                collected.Add(bucket[b]);
            }
        }

        if (collected.Count == 0)
        {
            return Array.Empty<int>();
        }

        var result = collected.ToArray();
        Array.Sort(result);
        return DedupeSortedInPlace(result);
    }

    private static int[]? GatherIndicesForClasses(
        AssetIndexArena arena,
        List<ClassIDType> types,
        int maxAllowedCount,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var merged = arena.GetIndicesForClassesSnapshot(types);
        return merged.Length <= maxAllowedCount ? merged : null;
    }

    private static int[] DedupeSortedInPlace(int[] sorted)
    {
        if (sorted.Length <= 1)
        {
            return sorted;
        }

        var write = 1;
        for (var i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] != sorted[write - 1])
            {
                sorted[write++] = sorted[i];
            }
        }

        if (write == sorted.Length)
        {
            return sorted;
        }

        var trimmed = new int[write];
        Array.Copy(sorted, trimmed, write);
        return trimmed;
    }

    private static bool CanResolveTypesToKnownBuckets(IReadOnlyList<string> structuredTypes, IReadOnlyList<string> inlineTypes)
    {
        for (var i = 0; i < structuredTypes.Count; i++)
        {
            if (!IsKnownTypeToken(structuredTypes[i]))
            {
                return false;
            }
        }

        for (var i = 0; i < inlineTypes.Count; i++)
        {
            if (!IsKnownTypeToken(inlineTypes[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKnownTypeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        for (var i = 0; i < KnownClassTypes.Length; i++)
        {
            var name = KnownClassTypes[i].Name;
            if (string.Equals(name, token, StringComparison.OrdinalIgnoreCase)
                || (name.Length > token.Length
                    && name.StartsWith(token, StringComparison.OrdinalIgnoreCase)
                    && name[token.Length] == ' '))
            {
                return true;
            }
        }

        return false;
    }

    private static List<ClassIDType> ResolveMatchingKnownTypes(
        IReadOnlyList<string> structuredTypes,
        IReadOnlyList<string> inlineTypes,
        IReadOnlyList<string> excludeTypes)
    {
        var matches = new List<ClassIDType>();
        for (var i = 0; i < KnownClassTypes.Length; i++)
        {
            var (type, name) = KnownClassTypes[i];
            if (structuredTypes.Count > 0 && !MatchesAnyTypeToken(name, structuredTypes))
            {
                continue;
            }
            if (inlineTypes.Count > 0 && !MatchesAnyTypeToken(name, inlineTypes))
            {
                continue;
            }
            if (excludeTypes.Count > 0 && MatchesAnyTypeToken(name, excludeTypes))
            {
                continue;
            }

            matches.Add(type);
        }

        return matches;
    }

    private static CompiledArenaNeedle[] CompileArenaNeedles(IReadOnlyList<string> terms)
    {
        var result = new CompiledArenaNeedle[terms.Count];
        for (var i = 0; i < terms.Count; i++)
        {
            result[i] = CompiledArenaNeedle.Create(terms[i]);
        }

        return result;
    }

    private static Regex[] ToRegexArray(IReadOnlyList<Regex> regexes)
    {
        var result = new Regex[regexes.Count];
        for (var i = 0; i < regexes.Count; i++)
        {
            result[i] = regexes[i];
        }

        return result;
    }

    private static long[] ToUniqueArray(IReadOnlyList<long> values)
    {
        if (values.Count == 1)
        {
            return new[] { values[0] };
        }

        var seen = new HashSet<long>(values.Count);
        var list = new List<long>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            if (seen.Add(values[i]))
            {
                list.Add(values[i]);
            }
        }

        return list.ToArray();
    }

    private static bool ContainsPathId(long[] values, HashSet<long>? set, long pathId)
    {
        if (set != null)
        {
            return set.Contains(pathId);
        }

        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] == pathId)
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryParseByteSize(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        var numEnd = 0;
        var seenDot = false;
        var hasDigits = false;
        UInt128 intPart = 0;
        UInt128 fracNum = 0;
        UInt128 fracDen = 1;
        // 10^28 fits cleanly alongside max unit multiplier (1024^3 < 1.1e9) inside UInt128 (max ~3.4e38).
        var maxFracDen = new UInt128(0x0000_0000_204F_CE5Eul, 0x3E25_0261_1000_0000ul);

        while (numEnd < span.Length)
        {
            var ch = span[numEnd];
            if (ch >= '0' && ch <= '9')
            {
                hasDigits = true;
                var digit = (uint)(ch - '0');
                if (!seenDot)
                {
                    if (intPart > ((UInt128)long.MaxValue - digit) / 10)
                    {
                        return false;
                    }

                    intPart = intPart * 10 + digit;
                }
                else if (fracDen < maxFracDen)
                {
                    fracNum = fracNum * 10 + digit;
                    fracDen *= 10;
                }

                numEnd++;
                continue;
            }

            if (ch == '.' && !seenDot)
            {
                seenDot = true;
                numEnd++;
                continue;
            }

            break;
        }

        if (!hasDigits)
        {
            return false;
        }

        var unitSpan = span[numEnd..].Trim();

        ulong multiplier;
        if (unitSpan.IsEmpty || unitSpan.Equals("b", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1UL;
        }
        else if (unitSpan.Equals("k", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("kb", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("kib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024UL;
        }
        else if (unitSpan.Equals("m", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("mb", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("mib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024UL * 1024UL;
        }
        else if (unitSpan.Equals("g", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("gb", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("gib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024UL * 1024UL * 1024UL;
        }
        else
        {
            return false;
        }

        if (intPart > (UInt128)(long.MaxValue / (long)multiplier))
        {
            return false;
        }

        var total = intPart * multiplier;
        if (seenDot && fracDen > 1 && fracNum > 0)
        {
            var scaled = fracNum * multiplier;
            var quot = scaled / fracDen;
            var rem = scaled % fracDen;
            if (rem * 2 >= fracDen)
            {
                quot += 1;
            }

            total += quot;
        }

        if (total > (UInt128)long.MaxValue)
        {
            return false;
        }

        bytes = (long)total;
        return true;
    }

    private static long? CombineMin(long? first, long? second)
    {
        if (first.HasValue && second.HasValue)
        {
            return Math.Max(first.Value, second.Value);
        }

        return first ?? second;
    }

    private static long? CombineMax(long? first, long? second)
    {
        if (first.HasValue && second.HasValue)
        {
            return Math.Min(first.Value, second.Value);
        }

        return first ?? second;
    }

    private static bool MatchesAnyTypeToken(string itemTypeName, IReadOnlyList<string> tokens)
    {
        if (string.IsNullOrEmpty(itemTypeName))
        {
            return false;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (string.Equals(itemTypeName, token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (itemTypeName.Length > token.Length
                && itemTypeName.StartsWith(token, StringComparison.OrdinalIgnoreCase)
                && itemTypeName[token.Length] == ' ')
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesPlainIncludeTerm(string term, AssetFilterTarget item)
    {
        if (ContainsIgnoreCase(item.Name, term)
            || ContainsIgnoreCase(item.Container, term)
            || ContainsIgnoreCase(item.TypeName, term)
            || ContainsIgnoreCase(item.SourceFile, term)
            || ContainsIgnoreCase(item.UniqueId, term))
        {
            return true;
        }

        if (item.PathId != 0 && AssetIndexArena.CanNeedleMatchPureAscii(term.AsSpan()))
        {
            Span<char> pathIdBuf = stackalloc char[32];
            if (item.PathId.TryFormat(pathIdBuf, out var len, default, CultureInfo.InvariantCulture)
                && pathIdBuf.Slice(0, len).Contains(term.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesPlainExcludeTerm(string term, AssetFilterTarget item)
    {
        if (ContainsIgnoreCase(item.Name, term)
            || ContainsIgnoreCase(item.Container, term)
            || ContainsIgnoreCase(item.TypeName, term)
            || ContainsIgnoreCase(item.SourceFile, term)
            || ContainsIgnoreCase(item.UniqueId, term))
        {
            return true;
        }

        if (item.PathId != 0 && AssetIndexArena.CanNeedleMatchPureAscii(term.AsSpan()))
        {
            Span<char> pathIdBuf = stackalloc char[32];
            if (item.PathId.TryFormat(pathIdBuf, out var len, default, CultureInfo.InvariantCulture)
                && pathIdBuf.Slice(0, len).Contains(term.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesRegexTarget(Regex regex, AssetFilterTarget item)
    {
        try
        {
            if ((!string.IsNullOrEmpty(item.Name) && regex.IsMatch(item.Name))
                || (!string.IsNullOrEmpty(item.Container) && regex.IsMatch(item.Container))
                || (!string.IsNullOrEmpty(item.TypeName) && regex.IsMatch(item.TypeName))
                || (!string.IsNullOrEmpty(item.SourceFile) && regex.IsMatch(item.SourceFile))
                || (!string.IsNullOrEmpty(item.UniqueId) && regex.IsMatch(item.UniqueId)))
            {
                return true;
            }

            if (item.PathId != 0)
            {
                Span<char> pathIdBuf = stackalloc char[32];
                if (item.PathId.TryFormat(pathIdBuf, out var len, default, CultureInfo.InvariantCulture)
                    && regex.IsMatch(pathIdBuf.Slice(0, len)))
                {
                    return true;
                }
            }

            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool MatchesRegexExcludeTarget(Regex regex, AssetFilterTarget item)
    {
        try
        {
            if ((!string.IsNullOrEmpty(item.Name) && regex.IsMatch(item.Name))
                || (!string.IsNullOrEmpty(item.Container) && regex.IsMatch(item.Container))
                || (!string.IsNullOrEmpty(item.TypeName) && regex.IsMatch(item.TypeName))
                || (!string.IsNullOrEmpty(item.SourceFile) && regex.IsMatch(item.SourceFile))
                || (!string.IsNullOrEmpty(item.UniqueId) && regex.IsMatch(item.UniqueId)))
            {
                return true;
            }

            if (item.PathId != 0)
            {
                Span<char> pathIdBuf = stackalloc char[32];
                if (item.PathId.TryFormat(pathIdBuf, out var len, default, CultureInfo.InvariantCulture)
                    && regex.IsMatch(pathIdBuf.Slice(0, len)))
                {
                    return true;
                }
            }

            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed so excluded assets never leak on a regex timeout.
            return true;
        }
    }

    private static bool ContainsIgnoreCase(string? haystack, string needle)
    {
        return !string.IsNullOrEmpty(haystack)
            && !string.IsNullOrEmpty(needle)
            && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string NormalizePathToken(string value)
    {
        return value.Replace('\\', '/');
    }

    private static void AddMultiValues(List<string> destination, string rawValue)
    {
        if (rawValue.IndexOf(',') < 0)
        {
            destination.Add(rawValue.Trim());
            return;
        }

        var parts = rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                destination.Add(part);
            }
        }
    }

    private static bool IsKnownFilterKey(string key)
    {
        return key.ToLowerInvariant() switch
        {
            "type" or "t"
            or "file" or "source" or "f"
            or "container" or "path" or "c"
            or "pathid" or "pid"
            or "minsize" or "min"
            or "maxsize" or "max"
            or "fav" or "favorite" or "bookmarked" or "bookmark"
            or "mod" or "modified" or "edited" => true,
            _ => false
        };
    }

    private static bool TrySplitKeyValue(string token, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;

        var colonIndex = token.IndexOf(':');
        if (colonIndex <= 0)
        {
            return false;
        }

        var candidateKey = token[..colonIndex].Trim();
        if (candidateKey.Length == 0
            || string.Equals(candidateKey, "regex", StringComparison.OrdinalIgnoreCase)
            || !IsKnownFilterKey(candidateKey))
        {
            return false;
        }

        key = candidateKey;
        value = token[(colonIndex + 1)..].Trim();
        return true;
    }

    private static bool TryParseBoolToken(string value, out bool result)
    {
        result = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "1", StringComparison.Ordinal)
            || string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }

        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "0", StringComparison.Ordinal)
            || string.Equals(trimmed, "no", StringComparison.OrdinalIgnoreCase))
        {
            result = false;
            return true;
        }

        return false;
    }

    private readonly record struct RawQueryToken(string Text, bool Negated, bool WasFullyQuoted);

    private static List<RawQueryToken> Tokenize(string input, out string? error)
    {
        error = null;
        var tokens = new List<RawQueryToken>();
        var sb = new StringBuilder();
        var i = 0;

        while (i < input.Length)
        {
            while (i < input.Length && char.IsWhiteSpace(input[i]))
            {
                i++;
            }

            if (i >= input.Length)
            {
                break;
            }

            var negated = false;
            if (input[i] == '-' && i + 1 < input.Length && !char.IsWhiteSpace(input[i + 1]))
            {
                negated = true;
                i++;
            }

            sb.Clear();
            var startedWithQuote = input[i] == '"';
            var hadUnquotedContent = false;
            var inQuotes = false;

            while (i < input.Length)
            {
                var ch = input[i];
                if (inQuotes)
                {
                    if (ch == '\\' && i + 1 < input.Length && (input[i + 1] == '"' || input[i + 1] == '\\'))
                    {
                        sb.Append(input[i + 1]);
                        i += 2;
                        continue;
                    }

                    if (ch == '"')
                    {
                        inQuotes = false;
                        i++;
                        continue;
                    }

                    sb.Append(ch);
                    i++;
                }
                else
                {
                    if (char.IsWhiteSpace(ch))
                    {
                        break;
                    }

                    if (ch == '"')
                    {
                        inQuotes = true;
                        i++;
                        continue;
                    }

                    hadUnquotedContent = true;
                    sb.Append(ch);
                    i++;
                }
            }

            if (inQuotes)
            {
                error ??= "Unterminated quoted phrase in filter query.";
            }

            if (sb.Length > 0)
            {
                tokens.Add(new RawQueryToken(sb.ToString(), negated, startedWithQuote && !hadUnquotedContent));
            }
        }

        return tokens;
    }
}
