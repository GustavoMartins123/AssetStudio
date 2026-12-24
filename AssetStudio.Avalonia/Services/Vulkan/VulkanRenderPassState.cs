using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed class VulkanRenderPassState
{
    internal uint[] ShadowDynamicOffsets { get; private set; } = new uint[32];
    internal int ShadowDynamicOffsetCount { get; private set; }
    internal ulong[] ShadowDescriptorSets { get; private set; } = new ulong[32];
    internal int ShadowDescriptorSetCount { get; private set; }

    internal ulong[] ShadowSetLayouts { get; private set; } = new ulong[32];
    internal ulong[] ShadowSetGenerations { get; private set; } = new ulong[32];
    internal ulong[] ShadowSetUnpackedBufferGens { get; private set; } = new ulong[32];
    internal ulong[] ShadowSetUnpackedTextureGens { get; private set; } = new ulong[32];
    internal ulong[] ShadowSetUnpackedSamplerGens { get; private set; } = new ulong[32];
    internal ulong[] ShadowSetBatchSeqs { get; private set; } = new ulong[32];
    internal byte[] ShadowSetUnpackedFallbackMask { get; private set; } = new byte[32];
    internal int[] ShadowSetDynamicOffsetStarts { get; private set; } = new int[32];
    internal int[] ShadowSetDynamicOffsetCounts { get; private set; } = new int[32];
    internal int ShadowSetStateCount { get; private set; }

    internal void EnsureSetStateCapacity(int setCount)
    {
        if (ShadowSetLayouts.Length >= setCount)
        {
            return;
        }
        int newSize = Math.Max(setCount, ShadowSetLayouts.Length * 2);
        var layouts = new ulong[newSize];
        var gens = new ulong[newSize];
        var bufGens = new ulong[newSize];
        var texGens = new ulong[newSize];
        var sampGens = new ulong[newSize];
        var batchSeqs = new ulong[newSize];
        var unpackedMasks = new byte[newSize];
        var dynStarts = new int[newSize];
        var dynCounts = new int[newSize];
        int copy = ShadowSetStateCount;
        if (copy > 0)
        {
            ShadowSetLayouts.AsSpan(0, copy).CopyTo(layouts);
            ShadowSetGenerations.AsSpan(0, copy).CopyTo(gens);
            ShadowSetUnpackedBufferGens.AsSpan(0, copy).CopyTo(bufGens);
            ShadowSetUnpackedTextureGens.AsSpan(0, copy).CopyTo(texGens);
            ShadowSetUnpackedSamplerGens.AsSpan(0, copy).CopyTo(sampGens);
            ShadowSetBatchSeqs.AsSpan(0, copy).CopyTo(batchSeqs);
            ShadowSetUnpackedFallbackMask.AsSpan(0, copy).CopyTo(unpackedMasks);
            ShadowSetDynamicOffsetStarts.AsSpan(0, copy).CopyTo(dynStarts);
            ShadowSetDynamicOffsetCounts.AsSpan(0, copy).CopyTo(dynCounts);
        }
        ShadowSetLayouts = layouts;
        ShadowSetGenerations = gens;
        ShadowSetUnpackedBufferGens = bufGens;
        ShadowSetUnpackedTextureGens = texGens;
        ShadowSetUnpackedSamplerGens = sampGens;
        ShadowSetBatchSeqs = batchSeqs;
        ShadowSetUnpackedFallbackMask = unpackedMasks;
        ShadowSetDynamicOffsetStarts = dynStarts;
        ShadowSetDynamicOffsetCounts = dynCounts;
    }

    internal bool CanReuseSetState(
        int setIndex,
        ulong setLayout,
        ulong setGeneration,
        ulong unpackedBufferGen,
        ulong unpackedTextureGen,
        ulong unpackedSamplerGen,
        ulong batchSequence)
    {
        if ((uint)setIndex >= (uint)ShadowSetStateCount)
        {
            return false;
        }
        if (ShadowSetLayouts[setIndex] != setLayout ||
            ShadowSetBatchSeqs[setIndex] != batchSequence ||
            ShadowSetGenerations[setIndex] != setGeneration)
        {
            return false;
        }
        byte mask = ShadowSetUnpackedFallbackMask[setIndex];
        return ((mask & 1) == 0 || ShadowSetUnpackedBufferGens[setIndex] == unpackedBufferGen)
            && ((mask & 2) == 0 || ShadowSetUnpackedTextureGens[setIndex] == unpackedTextureGen)
            && ((mask & 4) == 0 || ShadowSetUnpackedSamplerGens[setIndex] == unpackedSamplerGen);
    }

    internal void CacheSetState(
        int setIndex,
        ulong setLayout,
        ulong setHandle,
        ulong setGeneration,
        ulong unpackedBufferGen,
        ulong unpackedTextureGen,
        ulong unpackedSamplerGen,
        byte unpackedFallbackMask,
        ulong batchSequence,
        int dynamicOffsetStart,
        int dynamicOffsetCount)
    {
        if (setIndex >= ShadowDescriptorSets.Length)
        {
            var grown = new ulong[Math.Max(setIndex + 1, ShadowDescriptorSets.Length * 2)];
            ShadowDescriptorSets.AsSpan(0, Math.Min(ShadowDescriptorSetCount, ShadowDescriptorSets.Length)).CopyTo(grown);
            ShadowDescriptorSets = grown;
        }
        EnsureSetStateCapacity(setIndex + 1);
        if (setIndex >= ShadowSetStateCount)
        {
            int oldCount = ShadowSetStateCount;
            int newCount = setIndex + 1;
            ShadowSetLayouts.AsSpan(oldCount, newCount - oldCount).Clear();
            ShadowSetBatchSeqs.AsSpan(oldCount, newCount - oldCount).Clear();
            ShadowSetStateCount = newCount;
        }
        ShadowDescriptorSets[setIndex] = setHandle;
        ShadowSetLayouts[setIndex] = setLayout;
        ShadowSetGenerations[setIndex] = setGeneration;
        ShadowSetUnpackedBufferGens[setIndex] = unpackedBufferGen;
        ShadowSetUnpackedTextureGens[setIndex] = unpackedTextureGen;
        ShadowSetUnpackedSamplerGens[setIndex] = unpackedSamplerGen;
        ShadowSetUnpackedFallbackMask[setIndex] = unpackedFallbackMask;
        ShadowSetBatchSeqs[setIndex] = batchSequence;
        ShadowSetDynamicOffsetStarts[setIndex] = dynamicOffsetStart;
        ShadowSetDynamicOffsetCounts[setIndex] = dynamicOffsetCount;
    }

    internal void CacheDynamicOffsets(ReadOnlySpan<uint> offsets)
    {
        // The pipeline layout has already validated the count against this device's limits.
        if (offsets.Length > ShadowDynamicOffsets.Length)
            ShadowDynamicOffsets = new uint[Math.Max(offsets.Length, ShadowDynamicOffsets.Length * 2)];
        offsets.CopyTo(ShadowDynamicOffsets);
        ShadowDynamicOffsetCount = offsets.Length;
    }

    internal bool MatchesDynamicOffsets(ReadOnlySpan<uint> offsets) =>
        offsets.SequenceEqual(ShadowDynamicOffsets.AsSpan(0, ShadowDynamicOffsetCount));

    internal void TrimSetStateCount(int count)
    {
        if (count < ShadowSetStateCount)
        {
            ShadowSetStateCount = count;
        }
        if (count == 0)
        {
            ShadowDescriptorSetCount = 0;
            ShadowDynamicOffsetCount = 0;
        }
    }

    internal void CacheDescriptorSets(ReadOnlySpan<ulong> sets)
    {
        if (sets.Length > ShadowDescriptorSets.Length)
            ShadowDescriptorSets = new ulong[Math.Max(sets.Length, ShadowDescriptorSets.Length * 2)];
        sets.CopyTo(ShadowDescriptorSets);
        ShadowDescriptorSetCount = sets.Length;
        if (sets.Length < ShadowSetStateCount)
        {
            ShadowSetStateCount = sets.Length;
        }
    }

    internal bool MatchesDescriptorSets(ReadOnlySpan<ulong> sets) =>
        sets.SequenceEqual(ShadowDescriptorSets.AsSpan(0, ShadowDescriptorSetCount));

    internal ulong ShadowBoundPipeline;
    internal VkViewport ShadowViewport;
    internal bool HasShadowViewport;
    internal VkRect2D ShadowScissor;
    internal bool HasShadowScissor;
    internal byte ShadowStencilRef;
    internal bool HasShadowStencilRef;
    internal float ShadowDepthBiasUnits, ShadowDepthBiasFactor;
    internal bool HasShadowDepthBias;
    internal ulong ShadowIndexBuffer, ShadowIndexOffset;
    internal uint ShadowIndexType;
    internal bool HasShadowIndex;
    internal readonly ulong[] ShadowVertexBuffers = new ulong[8];
    internal readonly ulong[] ShadowVertexOffsets = new ulong[8];
    internal int ShadowVertexCount;
    internal ulong ShadowDescriptorPipelineLayout;
    internal ulong ShadowDescriptorPipeline;

    internal void Reset()
    {
        ShadowBoundPipeline = 0;
        HasShadowViewport = false;
        HasShadowScissor = false;
        HasShadowStencilRef = false;
        HasShadowDepthBias = false;
        HasShadowIndex = false;
        ShadowIndexBuffer = 0;
        ShadowIndexOffset = 0;
        ShadowIndexType = 0;
        ShadowVertexCount = 0;
        ShadowDescriptorPipelineLayout = 0;
        ShadowDescriptorSetCount = 0;
        ShadowDynamicOffsetCount = 0;
        ShadowSetStateCount = 0;
        ShadowDescriptorPipeline = 0;
    }
}
