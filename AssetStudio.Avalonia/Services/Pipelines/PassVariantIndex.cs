#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Rules;

namespace AssetStudio.Avalonia.Services.Pipelines;

/// <summary>
/// Per-(ShaderPreviewReader, ShaderPreviewPassDefinition) immutable precomputed variant index.
/// Deduplicates vertex/pixel keyword variants, assigns compact integer keyword IDs, and buckets
/// compatible vertex/pixel stages by their shared keyword subset once per shader pass instead of
/// rebuilding tens of thousands of HashSets on every material.
/// Held via <see cref="ConditionalWeakTable{TKey, TValue}"/> so entries are automatically reclaimed
/// when the owning <see cref="ShaderPreviewReader"/> is evicted from cache.
/// </summary>
internal sealed class PassVariantIndex
{
    private static readonly ConditionalWeakTable<ShaderPreviewReader,
        ConditionalWeakTable<ShaderPreviewPassDefinition, Lazy<PassVariantIndex>>> Cache = new();

    internal readonly struct IndexedVariant(int[] keywordIds, int sharedBucketId)
    {
        public readonly int[] KeywordIds = keywordIds;
        public readonly int SharedBucketId = sharedBucketId;
    }

    internal readonly string[] Keywords;
    internal readonly Dictionary<string, int> KeywordToId;
    internal readonly bool[] InVertex;
    internal readonly bool[] InPixel;
    internal readonly bool[] InShared;
    internal readonly bool[] IsStructural;
    internal readonly bool[] IsSevereIncompatible;
    internal readonly bool[] IsSevereUniversal;
    internal readonly bool[] IsSoftInstancingOrProbe;
    internal readonly bool[] IsLightmap;
    internal readonly bool[] IsEmulatedRuntime;
    internal readonly bool[] IsUnsupportedUniversal;
    internal readonly bool[] IsDisfavoredRuntime;
    internal readonly bool[] IsDisfavoredUniversal;

    internal readonly IndexedVariant[] VertexVariants;
    internal readonly IndexedVariant[] PixelVariants;
    internal readonly int BucketCount;
    internal readonly int[] BucketSharedCounts;
    internal readonly int[][] VertexIndicesByBucket;

    private PassVariantIndex(
        string[] keywords,
        Dictionary<string, int> keywordToId,
        bool[] inVertex,
        bool[] inPixel,
        bool[] inShared,
        IndexedVariant[] vertexVariants,
        IndexedVariant[] pixelVariants,
        int[] bucketSharedCounts,
        int[][] vertexIndicesByBucket)
    {
        Keywords = keywords;
        KeywordToId = keywordToId;
        InVertex = inVertex;
        InPixel = inPixel;
        InShared = inShared;
        VertexVariants = vertexVariants;
        PixelVariants = pixelVariants;
        BucketCount = bucketSharedCounts.Length;
        BucketSharedCounts = bucketSharedCounts;
        VertexIndicesByBucket = vertexIndicesByBucket;

        int k = keywords.Length;
        IsStructural = new bool[k];
        IsSevereIncompatible = new bool[k];
        IsSevereUniversal = new bool[k];
        IsSoftInstancingOrProbe = new bool[k];
        IsLightmap = new bool[k];
        IsEmulatedRuntime = new bool[k];
        IsUnsupportedUniversal = new bool[k];
        IsDisfavoredRuntime = new bool[k];
        IsDisfavoredUniversal = new bool[k];

        for (int i = 0; i < k; i++)
        {
            string kw = keywords[i];
            IsStructural[i] = RenderPipelineKeywordMatcher.StructuralSurfaceKeywords.Contains(kw);
            bool severeIncompat = RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(kw);
            IsSevereIncompatible[i] = severeIncompat;
            IsSevereUniversal[i] = severeIncompat || UrpPipelineRules.IsSevereUnsupportedUniversalKeyword(kw);
            bool soft = RenderPipelineKeywordMatcher.SoftInstancingOrProbeKeywords.Contains(kw);
            IsSoftInstancingOrProbe[i] = soft;
            bool lm = RenderPipelineKeywordMatcher.LightmapKeywords.Contains(kw);
            IsLightmap[i] = lm;
            bool emulated = RenderPipelineKeywordMatcher.EmulatedRuntimeKeywords.Contains(kw);
            IsEmulatedRuntime[i] = emulated;
            bool unsupUniversal = UrpPipelineRules.UnsupportedUniversalKeywordSet.Contains(kw);
            IsUnsupportedUniversal[i] = unsupUniversal;
            bool disfavoredRuntime = severeIncompat || soft || lm || emulated;
            IsDisfavoredRuntime[i] = disfavoredRuntime;
            IsDisfavoredUniversal[i] = unsupUniversal || disfavoredRuntime;
        }
    }

    internal static PassVariantIndex GetOrCreate(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass)
    {
        var passMap = Cache.GetOrCreateValue(reader);
        var lazy = passMap.GetValue(
            pass,
            p => new Lazy<PassVariantIndex>(() => Build(reader, p), LazyThreadSafetyMode.ExecutionAndPublication));
        return lazy.Value;
    }

    internal HashSet<string> MaterializeUnion(int pixelIdx, int vertexIdx)
    {
        var pIds = PixelVariants[pixelIdx].KeywordIds;
        var vIds = VertexVariants[vertexIdx].KeywordIds;
        var result = new HashSet<string>(pIds.Length + vIds.Length, StringComparer.Ordinal);
        for (int i = 0; i < pIds.Length; i++)
        {
            result.Add(Keywords[pIds[i]]);
        }
        for (int i = 0; i < vIds.Length; i++)
        {
            result.Add(Keywords[vIds[i]]);
        }
        return result;
    }

    private static PassVariantIndex Build(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass)
    {
        var keywordToId = new Dictionary<string, int>(StringComparer.Ordinal);
        var keywordList = new List<string>(64);
        var inVertexList = new List<bool>(64);
        var inPixelList = new List<bool>(64);

        int GetOrAddKeywordId(string kw, bool isVertex)
        {
            if (!keywordToId.TryGetValue(kw, out int id))
            {
                id = keywordList.Count;
                keywordToId.Add(kw, id);
                keywordList.Add(kw);
                inVertexList.Add(isVertex);
                inPixelList.Add(!isVertex);
            }
            else if (isVertex)
            {
                inVertexList[id] = true;
            }
            else
            {
                inPixelList[id] = true;
            }
            return id;
        }

        var rawVertex = DeduplicateRawVariants(reader.GetVariantKeywords(pass, vertex: true), isVertex: true, GetOrAddKeywordId);
        var rawPixel = DeduplicateRawVariants(reader.GetVariantKeywords(pass, vertex: false), isVertex: false, GetOrAddKeywordId);

        int k = keywordList.Count;
        var keywords = keywordList.ToArray();
        var inVertex = inVertexList.ToArray();
        var inPixel = inPixelList.ToArray();
        var inShared = new bool[k];
        for (int i = 0; i < k; i++)
        {
            inShared[i] = inVertex[i] && inPixel[i];
        }

        var bucketMap = new Dictionary<int[], int>(IntArrayEqualityComparer.Instance);
        var bucketSharedCounts = new List<int>(64);
        var bucketVertexLists = new List<List<int>>(64);
        var sharedScratch = new List<int>(16);

        int GetOrAddBucket(int[] kwIds, bool createIfMissing)
        {
            sharedScratch.Clear();
            for (int i = 0; i < kwIds.Length; i++)
            {
                int id = kwIds[i];
                if (inShared[id])
                {
                    sharedScratch.Add(id);
                }
            }

            int[] sharedKey = sharedScratch.Count == 0 ? Array.Empty<int>() : sharedScratch.ToArray();
            if (bucketMap.TryGetValue(sharedKey, out int bucketId))
            {
                return bucketId;
            }
            if (!createIfMissing)
            {
                return -1;
            }

            bucketId = bucketSharedCounts.Count;
            bucketMap.Add(sharedKey, bucketId);
            bucketSharedCounts.Add(sharedKey.Length);
            bucketVertexLists.Add(new List<int>(4));
            return bucketId;
        }

        var vertexVariants = new IndexedVariant[rawVertex.Count];
        for (int i = 0; i < rawVertex.Count; i++)
        {
            int[] ids = rawVertex[i];
            int bucketId = GetOrAddBucket(ids, createIfMissing: true);
            vertexVariants[i] = new IndexedVariant(ids, bucketId);
            bucketVertexLists[bucketId].Add(i);
        }

        var pixelVariants = new IndexedVariant[rawPixel.Count];
        for (int i = 0; i < rawPixel.Count; i++)
        {
            int[] ids = rawPixel[i];
            int bucketId = GetOrAddBucket(ids, createIfMissing: false);
            pixelVariants[i] = new IndexedVariant(ids, bucketId);
        }

        var vertexIndicesByBucket = new int[bucketVertexLists.Count][];
        for (int b = 0; b < bucketVertexLists.Count; b++)
        {
            vertexIndicesByBucket[b] = bucketVertexLists[b].ToArray();
        }

        return new PassVariantIndex(
            keywords,
            keywordToId,
            inVertex,
            inPixel,
            inShared,
            vertexVariants,
            pixelVariants,
            bucketSharedCounts.ToArray(),
            vertexIndicesByBucket);
    }

    private static List<int[]> DeduplicateRawVariants(
        IEnumerable<IReadOnlyList<string>> variants,
        bool isVertex,
        Func<string, bool, int> getOrAddId)
    {
        var result = new List<int[]>();
        var seen = new HashSet<int[]>(IntArrayEqualityComparer.Instance);
        var scratch = new List<int>(16);

        foreach (var list in variants)
        {
            scratch.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                scratch.Add(getOrAddId(list[i], isVertex));
            }

            int[] ids;
            if (scratch.Count == 0)
            {
                ids = Array.Empty<int>();
            }
            else if (scratch.Count == 1)
            {
                ids = [scratch[0]];
            }
            else
            {
                scratch.Sort();
                int write = 1;
                for (int i = 1; i < scratch.Count; i++)
                {
                    if (scratch[i] != scratch[write - 1])
                    {
                        scratch[write++] = scratch[i];
                    }
                }
                ids = new int[write];
                for (int i = 0; i < write; i++)
                {
                    ids[i] = scratch[i];
                }
            }

            if (seen.Add(ids))
            {
                result.Add(ids);
            }
        }

        return result;
    }

    private sealed class IntArrayEqualityComparer : IEqualityComparer<int[]>
    {
        internal static readonly IntArrayEqualityComparer Instance = new();

        public bool Equals(int[]? x, int[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x == null || y == null || x.Length != y.Length) return false;
            return x.AsSpan().SequenceEqual(y.AsSpan());
        }

        public int GetHashCode(int[] obj)
        {
            var hc = new HashCode();
            hc.Add(obj.Length);
            for (int i = 0; i < obj.Length; i++)
            {
                hc.Add(obj[i]);
            }
            return hc.ToHashCode();
        }
    }
}
