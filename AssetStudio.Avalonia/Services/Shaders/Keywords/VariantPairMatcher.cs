using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Keywords;

/// <summary>
/// Unified O(V + P) and top-4-per-bucket variant pair matcher over <see cref="PassVariantIndex"/>.
/// Consolidates Universal (minimum-penalty, length-tie-broken) and Standard (maximum-score)
/// relaxed keyword matching into a single engine while preserving exact scoring and tie-breaking.
/// </summary>
internal static class VariantPairMatcher
{
    private const int MaxVertexMatchesPerBucket = 4;

    private sealed class StandardRelaxedPassCache
    {
        public readonly ConcurrentDictionary<(IntPtr MethodPtr, string DesiredKey, string? AllowedKey), HashSet<string>> StaticPredicateChoices = new();
        public readonly ConditionalWeakTable<object, ConcurrentDictionary<(IntPtr MethodPtr, string DesiredKey, string? AllowedKey), HashSet<string>>> TargetPredicateChoices = new();
    }

    // Only keyword selection is shared. Render state and compatibility depend on each material.
    private static readonly ConditionalWeakTable<ShaderPreviewReader,
        ConditionalWeakTable<ShaderPreviewPassDefinition, ConcurrentDictionary<(string, string?), HashSet<string>>>> UniversalFirstChoices = new();

    private static readonly ConditionalWeakTable<ShaderPreviewReader,
        ConditionalWeakTable<ShaderPreviewPassDefinition, StandardRelaxedPassCache>> StandardRelaxedFirstChoices = new();

    internal readonly struct RankedVariantPair(int cost, int count, int pixelIndex, int vertexIndex)
    {
        public readonly int Cost = cost;
        public readonly int Count = count;
        public readonly int PixelIndex = pixelIndex;
        public readonly int VertexIndex = vertexIndex;
    }

    internal static LegacyShaderPreviewPass PrepareUniversalPassBestMatch(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlySet<string>? allowedRuntimeKeywords = null,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
    {
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        if (index.VertexVariants.Length == 0 || index.PixelVariants.Length == 0)
        {
            throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 variants.");
        }

        var choices = UniversalFirstChoices.GetOrCreateValue(reader).GetOrCreateValue(pass);
        var key = BuildFilteredKeywordCacheKey(index, materialKeywords, allowedRuntimeKeywords);
        choices.TryGetValue(key, out var first);
        Exception? lastError = null;
        List<string>? failureReasons = null;
        HashSet<string>? seenFailureReasons = null;
        if (first != null && TryPrepare(first, "cached") is { } cached)
        {
            return cached;
        }

        int k = index.Keywords.Length;
        Span<int> vertexPresentCost = k <= 256 ? stackalloc int[k] : new int[k];
        Span<int> pixelPresentCost = k <= 256 ? stackalloc int[k] : new int[k];
        BuildUniversalCostTables(
            index, materialKeywords, allowedRuntimeKeywords,
            vertexPresentCost, pixelPresentCost,
            out int baseVertexCost, out int basePixelCost);

        // Fast O(V + P) path: find the globally optimal compatible (pixel, vertex) pair with zero
        // per-variant HashSet allocations and try it directly before ranking fallback pairs.
        if (first == null && TryFindBestPair(index, baseVertexCost, vertexPresentCost, basePixelCost, pixelPresentCost, tieBreakByLength: true, out var bestPair))
        {
            var bestSet = index.MaterializeUnion(bestPair.PixelIndex, bestPair.VertexIndex);
            choices.TryAdd(key, bestSet);
            if (TryPrepare(bestSet, "primary") is { } preparedBest)
            {
                return preparedBest;
            }
            first = bestSet;
        }

        var rankedPairs = RankCandidatePairs(
            index, baseVertexCost, vertexPresentCost, basePixelCost, pixelPresentCost,
            tieBreakByLength: true);
        if (first == null && rankedPairs.Count > 0)
        {
            choices.TryAdd(key, index.MaterializeUnion(rankedPairs[0].PixelIndex, rankedPairs[0].VertexIndex));
        }

        int startIdx = first == null ? 0 : 1;
        for (int i = startIdx; i < rankedPairs.Count; i++)
        {
            var candidateSet = index.MaterializeUnion(rankedPairs[i].PixelIndex, rankedPairs[i].VertexIndex);
            if (TryPrepare(candidateSet, $"candidate[{i}]") is { } prepared)
            {
                return prepared;
            }
        }

        string details = failureReasons is { Count: > 0 }
            ? $" Attempts: {string.Join("; ", failureReasons)}"
            : (lastError != null ? $" {lastError.Message}" : string.Empty);
        throw new NotSupportedException(
            $"Pass '{pass.DisplayName}' has no compatible Direct3D 11 Universal variant.{details}",
            lastError);

        LegacyShaderPreviewPass? TryPrepare(IReadOnlySet<string> enabled, string label)
        {
            try
            {
                var prepared = reader.PreparePass(subShader, pass, enabled, values);
                if (isPassCompatible == null || isPassCompatible(prepared))
                {
                    return prepared;
                }
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"{label}[{FormatKeywordSet(enabled)}]",
                    "failed compatibility predicate");
            }
            catch (InvalidDataException ex) when (ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                throw new NotSupportedException(
                    $"Pass '{pass.DisplayName}' cannot decode its Direct3D 11 program blob. {ex.Message}",
                    ex);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
            {
                lastError ??= ex;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"{label}[{FormatKeywordSet(enabled)}]",
                    ex.Message);
            }
            return null;
        }
    }

    internal static IReadOnlySet<string> ChooseUniversalKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords = null)
    {
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        if (index.VertexVariants.Length == 0 || index.PixelVariants.Length == 0)
        {
            throw new NotSupportedException($"Pass '{pass.DisplayName}' has no Direct3D 11 variants.");
        }

        int k = index.Keywords.Length;
        Span<int> vertexPresentCost = k <= 256 ? stackalloc int[k] : new int[k];
        Span<int> pixelPresentCost = k <= 256 ? stackalloc int[k] : new int[k];
        BuildUniversalCostTables(
            index, materialKeywords, allowedRuntimeKeywords,
            vertexPresentCost, pixelPresentCost,
            out int baseVertexCost, out int basePixelCost);

        if (TryFindBestPair(index, baseVertexCost, vertexPresentCost, basePixelCost, pixelPresentCost, tieBreakByLength: true, out var bestPair))
        {
            return index.MaterializeUnion(bestPair.PixelIndex, bestPair.VertexIndex);
        }

        throw new NotSupportedException($"Pass '{pass.DisplayName}' has no matching Direct3D 11 vertex and pixel variant pair.");
    }

    internal static LegacyShaderPreviewPass PrepareStandardRelaxed(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> desiredKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        LegacyShaderPreviewPass? initialFallback)
    {
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        if (index.VertexVariants.Length == 0 || index.PixelVariants.Length == 0)
        {
            return initialFallback ?? reader.PreparePass(subShader, pass, desiredKeywords, values);
        }

        var standardCache = StandardRelaxedFirstChoices.GetOrCreateValue(reader).GetOrCreateValue(pass);
        var (desiredKey, allowedKey) = BuildFilteredKeywordCacheKey(index, desiredKeywords, allowedRuntimeKeywords);
        var predicateDict = GetStandardPredicateDictionary(standardCache, isPassCompatible);
        var predicateMethodPtr = isPassCompatible == null ? IntPtr.Zero : isPassCompatible.Method.MethodHandle.Value;
        var memoKey = (predicateMethodPtr, desiredKey, allowedKey);

        Exception? lastError = null;
        List<string>? failureReasons = null;
        HashSet<string>? seenFailureReasons = null;
        LegacyShaderPreviewPass? compiledFallback = initialFallback;
        if (predicateDict.TryGetValue(memoKey, out var cachedChoice))
        {
            try
            {
                var cachedPrepared = reader.PreparePass(subShader, pass, cachedChoice, values);
                if (isPassCompatible == null || isPassCompatible(cachedPrepared))
                {
                    return cachedPrepared;
                }
                compiledFallback ??= cachedPrepared;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"cached[{FormatKeywordSet(cachedChoice)}]",
                    "failed compatibility predicate");
            }
            catch (InvalidDataException ex) when (ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                throw new NotSupportedException(
                    $"Pass '{pass.DisplayName}' cannot decode its D3D11 program blob. {ex.Message}",
                    ex);
            }
            catch (NotSupportedException ex)
            {
                lastError ??= ex;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"cached[{FormatKeywordSet(cachedChoice)}]",
                    ex.Message);
            }
            catch (InvalidDataException ex)
            {
                lastError ??= ex;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"cached[{FormatKeywordSet(cachedChoice)}]",
                    ex.Message);
            }
        }

        int k = index.Keywords.Length;
        Span<int> vertexPresentCost = k <= 256 ? stackalloc int[k] : new int[k];
        Span<int> pixelPresentCost = k <= 256 ? stackalloc int[k] : new int[k];
        BuildStandardCostTables(
            index, desiredKeywords, allowedRuntimeKeywords,
            vertexPresentCost, pixelPresentCost,
            out int baseVertexCost, out int basePixelCost);

        int excludeP = -1;
        int excludeV = -1;

        if (TryFindBestPair(index, baseVertexCost, vertexPresentCost, basePixelCost, pixelPresentCost, tieBreakByLength: false, out var bestPair))
        {
            excludeP = bestPair.PixelIndex;
            excludeV = bestPair.VertexIndex;
            HashSet<string>? bestSet = null;
            try
            {
                bestSet = index.MaterializeUnion(bestPair.PixelIndex, bestPair.VertexIndex);
                var prepared = reader.PreparePass(subShader, pass, bestSet, values);
                if (isPassCompatible == null || isPassCompatible(prepared))
                {
                    predicateDict[memoKey] = bestSet;
                    return prepared;
                }
                compiledFallback ??= prepared;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"primary[{FormatKeywordSet(bestSet)}]",
                    "failed compatibility predicate");
            }
            catch (InvalidDataException ex) when (ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                throw new NotSupportedException(
                    $"Pass '{pass.DisplayName}' cannot decode its D3D11 program blob. {ex.Message}",
                    ex);
            }
            catch (NotSupportedException ex)
            {
                lastError ??= ex;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"primary[{FormatKeywordSet(bestSet)}]",
                    ex.Message);
            }
            catch (InvalidDataException ex)
            {
                lastError ??= ex;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"primary[{FormatKeywordSet(bestSet)}]",
                    ex.Message);
            }
        }

        var ranked = RankCandidatePairs(
            index, baseVertexCost, vertexPresentCost, basePixelCost, pixelPresentCost,
            tieBreakByLength: false, excludePixelIndex: excludeP, excludeVertexIndex: excludeV);

        for (int i = 0; i < ranked.Count; i++)
        {
            var candidate = ranked[i];
            HashSet<string>? candidateSet = null;
            try
            {
                candidateSet = index.MaterializeUnion(candidate.PixelIndex, candidate.VertexIndex);
                var prepared = reader.PreparePass(subShader, pass, candidateSet, values);
                if (isPassCompatible == null || isPassCompatible(prepared))
                {
                    predicateDict[memoKey] = candidateSet;
                    return prepared;
                }
                compiledFallback ??= prepared;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"candidate[{i}][{FormatKeywordSet(candidateSet)}]",
                    "failed compatibility predicate");
            }
            catch (InvalidDataException ex) when (ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                throw new NotSupportedException(
                    $"Pass '{pass.DisplayName}' cannot decode its D3D11 program blob. {ex.Message}",
                    ex);
            }
            catch (NotSupportedException ex)
            {
                lastError ??= ex;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"candidate[{i}][{FormatKeywordSet(candidateSet)}]",
                    ex.Message);
            }
            catch (InvalidDataException ex)
            {
                lastError ??= ex;
                RecordCandidateFailure(
                    ref failureReasons,
                    ref seenFailureReasons,
                    $"candidate[{i}][{FormatKeywordSet(candidateSet)}]",
                    ex.Message);
            }
        }

        if (compiledFallback != null)
        {
            if (failureReasons is { Count: > 0 })
            {
                Logger.Warning($"Pass '{pass.DisplayName}' returned fallback variant after candidate failures: {string.Join("; ", failureReasons)}");
            }
            return compiledFallback;
        }

        if (lastError != null || failureReasons is { Count: > 0 })
        {
            string details = failureReasons is { Count: > 0 }
                ? string.Join("; ", failureReasons)
                : lastError!.Message;
            throw new NotSupportedException(
                $"Pass '{pass.DisplayName}' has no compatible D3D11 variant after relaxed keyword matching. Attempts: {details}",
                lastError);
        }

        return reader.PreparePass(subShader, pass, desiredKeywords, values);
    }

    private static void RecordCandidateFailure(
        ref List<string>? failureReasons,
        ref HashSet<string>? seenFailureReasons,
        string candidateLabel,
        string reason)
    {
        string entry = $"{candidateLabel}: {reason}";
        seenFailureReasons ??= new HashSet<string>(StringComparer.Ordinal);
        if (!seenFailureReasons.Add(entry))
        {
            return;
        }
        failureReasons ??= new List<string>(4);
        failureReasons.Add(entry);
    }

    private static string FormatKeywordSet(IReadOnlySet<string>? keywords)
    {
        if (keywords == null || keywords.Count == 0)
        {
            return "<none>";
        }
        var sorted = new string[keywords.Count];
        int i = 0;
        foreach (string kw in keywords)
        {
            sorted[i++] = kw;
        }
        if (sorted.Length > 1)
        {
            Array.Sort(sorted, StringComparer.Ordinal);
        }
        return string.Join(",", sorted);
    }

    internal static int ScoreUniversalVariant(
        IReadOnlySet<string> keywords,
        IReadOnlySet<string> wanted,
        IReadOnlySet<string>? allowedRuntimeKeywords = null)
    {
        int score = 0;
        foreach (string kw in wanted)
        {
            if (!keywords.Contains(kw))
            {
                bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(kw);
                score += RenderPipelineKeywordMatcher.StructuralSurfaceKeywords.Contains(kw)
                    ? 10000
                    : (isAllowedRuntime ? 60 : 100);
            }
        }

        foreach (string keyword in keywords)
        {
            if (wanted.Contains(keyword))
            {
                continue;
            }

            bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(keyword);
            if (UrpPipelineRules.IsSevereUnsupportedUniversalKeyword(keyword) ||
                RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(keyword))
            {
                score += 50000;
            }
            else if (RenderPipelineKeywordMatcher.SoftInstancingOrProbeKeywords.Contains(keyword))
            {
                score += isAllowedRuntime ? 2 : 750;
            }
            else if (RenderPipelineKeywordMatcher.LightmapKeywords.Contains(keyword))
            {
                score += isAllowedRuntime ? 2 : 500;
            }
            else if (RenderPipelineKeywordMatcher.StructuralSurfaceKeywords.Contains(keyword))
            {
                score += 200;
            }
            else if (isAllowedRuntime)
            {
                score += 2;
            }
            else if (UrpPipelineRules.UnsupportedUniversalKeywordSet.Contains(keyword) ||
                     RenderPipelineKeywordMatcher.EmulatedRuntimeKeywords.Contains(keyword))
            {
                score += 20;
            }
            else
            {
                score += 1;
            }
        }

        return score;
    }

    internal static int ScoreStandardVariant(
        IReadOnlySet<string> variant,
        IReadOnlySet<string> desired,
        IReadOnlySet<string>? stageKnown = null,
        IReadOnlySet<string>? allowedRuntimeKeywords = null)
    {
        int score = 0;

        foreach (string kw in desired)
        {
            bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(kw);
            if (!isAllowedRuntime && RenderPipelineKeywordMatcher.IsDisfavoredRuntimeKeyword(kw))
            {
                continue;
            }
            if (stageKnown != null && !stageKnown.Contains(kw))
            {
                continue;
            }
            if (!variant.Contains(kw))
            {
                score -= RenderPipelineKeywordMatcher.StructuralSurfaceKeywords.Contains(kw) ? 10000 : (isAllowedRuntime ? 60 : 100);
            }
        }

        foreach (string kw in variant)
        {
            bool isWanted = desired.Contains(kw);
            bool isAllowedRuntime = allowedRuntimeKeywords != null && allowedRuntimeKeywords.Contains(kw);
            if (RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(kw))
            {
                score -= 50000;
            }
            else if (RenderPipelineKeywordMatcher.SoftInstancingOrProbeKeywords.Contains(kw))
            {
                score -= isAllowedRuntime ? 2 : 750;
            }
            else if (isWanted && isAllowedRuntime)
            {
                score += 30;
            }
            else if (RenderPipelineKeywordMatcher.LightmapKeywords.Contains(kw))
            {
                score -= isAllowedRuntime ? 2 : 500;
            }
            else if (RenderPipelineKeywordMatcher.EmulatedRuntimeKeywords.Contains(kw))
            {
                score -= isAllowedRuntime ? 2 : 20;
            }
            else if (isWanted)
            {
                score += 25;
            }
            else if (RenderPipelineKeywordMatcher.StructuralSurfaceKeywords.Contains(kw))
            {
                score -= 200;
            }
            else
            {
                score -= 3;
            }
        }

        return score;
    }

    private static void BuildUniversalCostTables(
        PassVariantIndex index,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        Span<int> vertexPresentCost,
        Span<int> pixelPresentCost,
        out int baseVertexCost,
        out int basePixelCost)
    {
        int k = index.Keywords.Length;
        Span<bool> isAllowed = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<bool> isWantedVertex = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<bool> isWantedPixel = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<int> missingPenalty = k <= 256 ? stackalloc int[k] : new int[k];
        Span<int> extraPenalty = k <= 256 ? stackalloc int[k] : new int[k];

        if (allowedRuntimeKeywords != null)
        {
            foreach (string kw in allowedRuntimeKeywords)
            {
                if (index.KeywordToId.TryGetValue(kw, out int id))
                {
                    isAllowed[id] = true;
                }
            }
        }

        for (int id = 0; id < k; id++)
        {
            bool allowed = isAllowed[id];
            missingPenalty[id] = index.IsStructural[id] ? 10000 : (allowed ? 60 : 100);

            if (index.IsSevereUniversal[id])
            {
                extraPenalty[id] = 50000;
            }
            else if (index.IsSoftInstancingOrProbe[id])
            {
                extraPenalty[id] = allowed ? 2 : 750;
            }
            else if (index.IsLightmap[id])
            {
                extraPenalty[id] = allowed ? 2 : 500;
            }
            else if (index.IsStructural[id])
            {
                extraPenalty[id] = 200;
            }
            else if (allowed)
            {
                extraPenalty[id] = 2;
            }
            else if (index.IsUnsupportedUniversal[id] || index.IsEmulatedRuntime[id])
            {
                extraPenalty[id] = 20;
            }
            else
            {
                extraPenalty[id] = 1;
            }
        }

        baseVertexCost = 0;
        basePixelCost = 0;
        foreach (string kw in materialKeywords)
        {
            if (!index.KeywordToId.TryGetValue(kw, out int id))
            {
                continue;
            }
            if (index.IsDisfavoredUniversal[id] && !isAllowed[id])
            {
                continue;
            }
            if (index.InVertex[id] && !isWantedVertex[id])
            {
                isWantedVertex[id] = true;
                baseVertexCost += missingPenalty[id];
            }
            if (index.InPixel[id] && !isWantedPixel[id])
            {
                isWantedPixel[id] = true;
                basePixelCost += missingPenalty[id];
            }
        }

        for (int id = 0; id < k; id++)
        {
            vertexPresentCost[id] = isWantedVertex[id] ? -missingPenalty[id] : extraPenalty[id];
            pixelPresentCost[id] = isWantedPixel[id] ? -missingPenalty[id] : extraPenalty[id];
        }
    }

    private static void BuildStandardCostTables(
        PassVariantIndex index,
        IReadOnlySet<string> desiredKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        Span<int> vertexPresentCost,
        Span<int> pixelPresentCost,
        out int baseVertexCost,
        out int basePixelCost)
    {
        int k = index.Keywords.Length;
        Span<bool> isDesired = k <= 256 ? stackalloc bool[k] : new bool[k];
        Span<bool> isAllowed = k <= 256 ? stackalloc bool[k] : new bool[k];

        foreach (string kw in desiredKeywords)
        {
            if (index.KeywordToId.TryGetValue(kw, out int id))
            {
                isDesired[id] = true;
            }
        }
        if (allowedRuntimeKeywords != null)
        {
            foreach (string kw in allowedRuntimeKeywords)
            {
                if (index.KeywordToId.TryGetValue(kw, out int id))
                {
                    isAllowed[id] = true;
                }
            }
        }

        baseVertexCost = 0;
        basePixelCost = 0;

        for (int id = 0; id < k; id++)
        {
            bool wanted = isDesired[id];
            bool allowed = isAllowed[id];

            int presentDelta;
            if (index.IsSevereIncompatible[id])
            {
                presentDelta = -50000;
            }
            else if (index.IsSoftInstancingOrProbe[id])
            {
                presentDelta = allowed ? -2 : -750;
            }
            else if (wanted && allowed)
            {
                presentDelta = 30;
            }
            else if (index.IsLightmap[id])
            {
                presentDelta = allowed ? -2 : -500;
            }
            else if (index.IsEmulatedRuntime[id])
            {
                presentDelta = allowed ? -2 : -20;
            }
            else if (wanted)
            {
                presentDelta = 25;
            }
            else if (index.IsStructural[id])
            {
                presentDelta = -200;
            }
            else
            {
                presentDelta = -3;
            }

            int missingPen = 0;
            if (wanted && (allowed || !index.IsDisfavoredRuntime[id]))
            {
                missingPen = index.IsStructural[id] ? 10000 : (allowed ? 60 : 100);
            }

            if (missingPen != 0 && index.InVertex[id])
            {
                baseVertexCost += missingPen;
                vertexPresentCost[id] = -(presentDelta + missingPen);
            }
            else
            {
                vertexPresentCost[id] = -presentDelta;
            }

            if (missingPen != 0 && index.InPixel[id])
            {
                basePixelCost += missingPen;
                pixelPresentCost[id] = -(presentDelta + missingPen);
            }
            else
            {
                pixelPresentCost[id] = -presentDelta;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EvaluateVariantCost(int[] kwIds, int baseCost, ReadOnlySpan<int> presentCost)
    {
        int cost = baseCost;
        for (int i = 0; i < kwIds.Length; i++)
        {
            cost += presentCost[kwIds[i]];
        }
        return cost;
    }

    private static bool TryFindBestPair(
        PassVariantIndex index,
        int baseVertexCost,
        ReadOnlySpan<int> vertexPresentCost,
        int basePixelCost,
        ReadOnlySpan<int> pixelPresentCost,
        bool tieBreakByLength,
        out RankedVariantPair bestPair)
    {
        int bucketCount = index.BucketCount;
        var bestVertexIdx = new int[bucketCount];
        var bestVertexCost = new int[bucketCount];
        var bestVertexLen = tieBreakByLength ? new int[bucketCount] : null;
        Array.Fill(bestVertexIdx, -1);

        var vertexVariants = index.VertexVariants;
        for (int v = 0; v < vertexVariants.Length; v++)
        {
            var variant = vertexVariants[v];
            int b = variant.SharedBucketId;
            int vCost = EvaluateVariantCost(variant.KeywordIds, baseVertexCost, vertexPresentCost);
            int vLen = variant.KeywordIds.Length;
            if (bestVertexIdx[b] < 0
                || vCost < bestVertexCost[b]
                || (tieBreakByLength && vCost == bestVertexCost[b] && vLen < bestVertexLen![b]))
            {
                bestVertexIdx[b] = v;
                bestVertexCost[b] = vCost;
                if (tieBreakByLength)
                {
                    bestVertexLen![b] = vLen;
                }
            }
        }

        bool found = false;
        int globalBestCost = int.MaxValue;
        int globalBestCount = int.MaxValue;
        int globalBestP = -1;
        int globalBestV = -1;

        var pixelVariants = index.PixelVariants;
        var bucketSharedCounts = index.BucketSharedCounts;
        for (int p = 0; p < pixelVariants.Length; p++)
        {
            var variant = pixelVariants[p];
            int b = variant.SharedBucketId;
            if ((uint)b >= (uint)bucketCount)
            {
                continue;
            }
            int v = bestVertexIdx[b];
            if (v < 0)
            {
                continue;
            }

            int pCost = EvaluateVariantCost(variant.KeywordIds, basePixelCost, pixelPresentCost);
            int pairCost = pCost + bestVertexCost[b];
            int pairCount = tieBreakByLength
                ? variant.KeywordIds.Length + bestVertexLen![b] - bucketSharedCounts[b]
                : 0;
            if (!found
                || pairCost < globalBestCost
                || (tieBreakByLength && pairCost == globalBestCost && pairCount < globalBestCount))
            {
                found = true;
                globalBestCost = pairCost;
                globalBestCount = pairCount;
                globalBestP = p;
                globalBestV = v;
            }
        }

        bestPair = found ? new RankedVariantPair(globalBestCost, globalBestCount, globalBestP, globalBestV) : default;
        return found;
    }

    private static List<RankedVariantPair> RankCandidatePairs(
        PassVariantIndex index,
        int baseVertexCost,
        ReadOnlySpan<int> vertexPresentCost,
        int basePixelCost,
        ReadOnlySpan<int> pixelPresentCost,
        bool tieBreakByLength,
        int excludePixelIndex = -1,
        int excludeVertexIndex = -1)
    {
        int bucketCount = index.BucketCount;
        var vertexVariants = index.VertexVariants;
        var topVertexIdx = new int[bucketCount * MaxVertexMatchesPerBucket];
        var topVertexCost = new int[bucketCount * MaxVertexMatchesPerBucket];
        var topVertexLen = tieBreakByLength ? new int[bucketCount * MaxVertexMatchesPerBucket] : null;
        var topVertexCount = new int[bucketCount];

        for (int v = 0; v < vertexVariants.Length; v++)
        {
            var variant = vertexVariants[v];
            int b = variant.SharedBucketId;
            int vCost = EvaluateVariantCost(variant.KeywordIds, baseVertexCost, vertexPresentCost);
            int vLen = variant.KeywordIds.Length;

            int baseSlot = b * MaxVertexMatchesPerBucket;
            int curCount = topVertexCount[b];
            int insertPos = curCount;
            while (insertPos > 0)
            {
                int prevSlot = baseSlot + insertPos - 1;
                int prevCost = topVertexCost[prevSlot];
                if (vCost > prevCost || (vCost == prevCost && (!tieBreakByLength || vLen >= topVertexLen![prevSlot])))
                {
                    break;
                }
                if (insertPos < MaxVertexMatchesPerBucket)
                {
                    topVertexIdx[baseSlot + insertPos] = topVertexIdx[prevSlot];
                    topVertexCost[baseSlot + insertPos] = prevCost;
                    if (tieBreakByLength)
                    {
                        topVertexLen![baseSlot + insertPos] = topVertexLen[prevSlot];
                    }
                }
                insertPos--;
            }
            if (insertPos < MaxVertexMatchesPerBucket)
            {
                topVertexIdx[baseSlot + insertPos] = v;
                topVertexCost[baseSlot + insertPos] = vCost;
                if (tieBreakByLength)
                {
                    topVertexLen![baseSlot + insertPos] = vLen;
                }
                if (curCount < MaxVertexMatchesPerBucket)
                {
                    topVertexCount[b] = curCount + 1;
                }
            }
        }

        var pixelVariants = index.PixelVariants;
        var bucketSharedCounts = index.BucketSharedCounts;
        var pairs = new List<RankedVariantPair>(Math.Min(pixelVariants.Length * 2, tieBreakByLength ? 4096 : 1024));

        for (int p = 0; p < pixelVariants.Length; p++)
        {
            var variant = pixelVariants[p];
            int b = variant.SharedBucketId;
            if ((uint)b >= (uint)bucketCount)
            {
                continue;
            }
            int vCount = topVertexCount[b];
            if (vCount == 0)
            {
                continue;
            }

            int pCost = EvaluateVariantCost(variant.KeywordIds, basePixelCost, pixelPresentCost);
            int pLen = variant.KeywordIds.Length;
            int sharedLen = bucketSharedCounts[b];
            int baseSlot = b * MaxVertexMatchesPerBucket;
            for (int j = 0; j < vCount; j++)
            {
                int slot = baseSlot + j;
                int vIdx = topVertexIdx[slot];
                if (excludePixelIndex >= 0 && p == excludePixelIndex && vIdx == excludeVertexIndex)
                {
                    continue;
                }
                int pairCount = tieBreakByLength ? pLen + topVertexLen![slot] - sharedLen : 0;
                pairs.Add(new RankedVariantPair(pCost + topVertexCost[slot], pairCount, p, vIdx));
            }
        }

        if (tieBreakByLength)
        {
            pairs.Sort(static (a, b) =>
            {
                int cmp = a.Cost.CompareTo(b.Cost);
                return cmp != 0 ? cmp : a.Count.CompareTo(b.Count);
            });
        }
        else
        {
            pairs.Sort(static (a, b) => a.Cost.CompareTo(b.Cost));
        }

        return pairs;
    }

    private static ConcurrentDictionary<(IntPtr MethodPtr, string DesiredKey, string? AllowedKey), HashSet<string>> GetStandardPredicateDictionary(
        StandardRelaxedPassCache cache,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible)
    {
        if (isPassCompatible == null || isPassCompatible.Target == null)
        {
            return cache.StaticPredicateChoices;
        }

        return cache.TargetPredicateChoices.GetOrCreateValue(isPassCompatible.Target);
    }

    private static (string, string?) BuildFilteredKeywordCacheKey(
        PassVariantIndex index,
        IReadOnlySet<string> materialKeywords,
        IReadOnlySet<string>? allowedRuntimeKeywords)
    {
        string matKey = BuildFilteredSetKey(index, materialKeywords);
        string? allowedKey = allowedRuntimeKeywords == null ? null : BuildFilteredSetKey(index, allowedRuntimeKeywords);
        return (matKey, allowedKey);
    }

    private static string BuildFilteredSetKey(PassVariantIndex index, IReadOnlySet<string> set)
    {
        if (set.Count == 0)
        {
            return string.Empty;
        }
        List<string>? relevant = null;
        foreach (string kw in set)
        {
            if (index.KeywordToId.ContainsKey(kw))
            {
                (relevant ??= new List<string>(4)).Add(kw);
            }
        }
        if (relevant == null || relevant.Count == 0)
        {
            return string.Empty;
        }
        if (relevant.Count == 1)
        {
            return relevant[0];
        }
        relevant.Sort(StringComparer.Ordinal);
        return string.Join('\0', relevant);
    }
}
