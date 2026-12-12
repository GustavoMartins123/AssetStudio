#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AssetStudio.ProjectStorage;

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
        || MinByteSize.HasValue
        || MaxByteSize.HasValue
        || FavoritesFilter.HasValue
        || ModifiedFilter.HasValue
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
        => _cachedParsed ??= AssetAdvancedFilterEngine.Parse(QueryText, UseRegex);

    public string? DiagnosticError => GetParsed().DiagnosticError;

    public bool HasError => GetParsed().HasError;

    internal IReadOnlyList<string> GetStructuredTypes()
        => _cachedStructuredTypes ??= SplitTypeFilter(TypeFilter);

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
        long? minByteSize = null;
        long? maxByteSize = null;
        bool? favoritesFilter = null;
        bool? modifiedFilter = null;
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
                            pathIds.Add(parsedPathId);
                        }
                        continue;

                    case "minsize":
                    case "min":
                        if (!TryParseByteSize(value, out var parsedMin))
                        {
                            diagnosticError ??= $"Invalid minsize value '{value}'. Expected bytes or KB/MB/GB suffix.";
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
                            favoritesFilter = negated ? !parsedFav : parsedFav;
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
                            modifiedFilter = negated ? !parsedMod : parsedMod;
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
                        includeRegexList.Add(new Regex(
                            pattern,
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                            RegexMatchTimeout));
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
                        excludeRegexList.Add(new Regex(
                            pattern,
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                            RegexMatchTimeout));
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
            MinByteSize = minByteSize,
            MaxByteSize = maxByteSize,
            FavoritesFilter = favoritesFilter,
            ModifiedFilter = modifiedFilter,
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

    public static bool TryParseByteSize(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        var numEnd = 0;
        while (numEnd < span.Length)
        {
            var ch = span[numEnd];
            if ((ch >= '0' && ch <= '9') || ch == '.')
            {
                numEnd++;
                continue;
            }

            break;
        }

        if (numEnd == 0)
        {
            return false;
        }

        var numberSpan = span[..numEnd];
        var unitSpan = span[numEnd..].Trim();

        if (!double.TryParse(numberSpan, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var numericValue)
            || double.IsNaN(numericValue)
            || double.IsInfinity(numericValue)
            || numericValue < 0)
        {
            return false;
        }

        double multiplier;
        if (unitSpan.IsEmpty || unitSpan.Equals("b", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1d;
        }
        else if (unitSpan.Equals("k", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("kb", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("kib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024d;
        }
        else if (unitSpan.Equals("m", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("mb", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("mib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024d * 1024d;
        }
        else if (unitSpan.Equals("g", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("gb", StringComparison.OrdinalIgnoreCase)
            || unitSpan.Equals("gib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024d * 1024d * 1024d;
        }
        else
        {
            return false;
        }

        var computed = Math.Round(numericValue * multiplier, MidpointRounding.AwayFromZero);
        if (computed < 0d || computed > long.MaxValue)
        {
            return false;
        }

        bytes = (long)computed;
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

        if (item.PathId != 0
            && item.PathId.ToString(CultureInfo.InvariantCulture).Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesPlainExcludeTerm(string term, AssetFilterTarget item)
    {
        return ContainsIgnoreCase(item.Name, term)
            || ContainsIgnoreCase(item.Container, term)
            || ContainsIgnoreCase(item.TypeName, term)
            || ContainsIgnoreCase(item.SourceFile, term);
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

            if (item.PathId != 0
                && regex.IsMatch(item.PathId.ToString(CultureInfo.InvariantCulture)))
            {
                return true;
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
            return (!string.IsNullOrEmpty(item.Name) && regex.IsMatch(item.Name))
                || (!string.IsNullOrEmpty(item.Container) && regex.IsMatch(item.Container))
                || (!string.IsNullOrEmpty(item.TypeName) && regex.IsMatch(item.TypeName))
                || (!string.IsNullOrEmpty(item.SourceFile) && regex.IsMatch(item.SourceFile));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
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

    private static bool TrySplitKeyValue(string token, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;

        var colonIndex = token.IndexOf(':');
        if (colonIndex <= 0)
        {
            return false;
        }

        key = token[..colonIndex].Trim();
        value = token[(colonIndex + 1)..].Trim();
        return key.Length > 0;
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
