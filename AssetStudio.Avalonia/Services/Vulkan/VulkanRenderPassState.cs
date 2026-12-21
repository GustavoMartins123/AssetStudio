using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed class VulkanRenderPassState
{
    internal uint[] ShadowDynamicOffsets { get; private set; } = new uint[32];
    internal int ShadowDynamicOffsetCount { get; private set; }
    internal ulong[] ShadowDescriptorSets { get; private set; } = new ulong[32];
    internal int ShadowDescriptorSetCount { get; private set; }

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

    internal void CacheDescriptorSets(ReadOnlySpan<ulong> sets)
    {
        if (sets.Length > ShadowDescriptorSets.Length)
            ShadowDescriptorSets = new ulong[Math.Max(sets.Length, ShadowDescriptorSets.Length * 2)];
        sets.CopyTo(ShadowDescriptorSets);
        ShadowDescriptorSetCount = sets.Length;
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
    internal ulong ShadowDescriptorGen;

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
        ShadowDescriptorPipeline = 0;
        ShadowDescriptorGen = 0;
    }
}
