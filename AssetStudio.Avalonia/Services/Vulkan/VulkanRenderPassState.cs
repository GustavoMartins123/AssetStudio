using System;
using System.Collections.Generic;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed class VulkanRenderPassState
{
    private readonly Dictionary<(VkGraphicsPipelineResource Pipeline, PreviewPrimitiveTopology Topology), ulong> _passCompiledPipelines = new();
    private VkGraphicsPipelineResource? _mruCompiledPipeline;
    private PreviewPrimitiveTopology _mruCompiledTopology;
    private ulong _mruCompiledVkPipeline;

    internal bool HasActiveTargetSnapshot;
    internal int ActiveColorCount;
    internal readonly int[] ActiveColorHandleIds = new int[8];
    internal readonly VkTextureResource[] ActiveColorTargets = new VkTextureResource[8];
    internal readonly uint[] ActiveColorFormats = new uint[8];
    internal readonly ulong[] ActiveAttachmentViews = new ulong[9];
    internal int ActiveDepthHandleId;
    internal VkTextureResource? ActiveDepthTarget;
    internal uint ActiveDepthFormat;
    internal ulong ActiveDepthView;
    internal int ActiveRenderTargetArraySlice = -1;
    internal int ActiveRenderTargetMipSlice;
    internal RenderPassKey ActiveBaseRpKey;
    internal ulong ActiveBaseRenderPass;
    internal ulong ActiveRenderPass;
    internal ulong ActiveFramebuffer;
    internal uint ActiveSampleBits;
    internal uint ActiveFbWidth;
    internal uint ActiveFbHeight;
    internal uint ActiveFbLayers;
    internal bool ActiveHasDepth;
    internal bool ActiveHasStencil;

    internal bool MatchesActiveTargets(in PreviewRenderPassDesc desc)
    {
        if (!HasActiveTargetSnapshot ||
            desc.DepthTarget.Id != ActiveDepthHandleId ||
            desc.RenderTargetArraySlice != ActiveRenderTargetArraySlice ||
            desc.RenderTargetMipSlice != ActiveRenderTargetMipSlice)
        {
            return false;
        }
        if (desc.AdditionalColorTargets == null)
        {
            int count = 0;
            if (desc.ColorTarget.IsValid)
            {
                if (count >= ActiveColorCount || ActiveColorHandleIds[count] != desc.ColorTarget.Id) return false;
                count++;
            }
            if (desc.SecondaryColorTarget.IsValid)
            {
                if (count >= ActiveColorCount || ActiveColorHandleIds[count] != desc.SecondaryColorTarget.Id) return false;
                count++;
            }
            return count == ActiveColorCount;
        }
        Span<GpuTextureHandle> handles = stackalloc GpuTextureHandle[8];
        int actualCount = desc.CopyColorTargets(handles);
        if (actualCount != ActiveColorCount)
        {
            return false;
        }
        for (int i = 0; i < actualCount; i++)
        {
            if (ActiveColorHandleIds[i] != handles[i].Id)
            {
                return false;
            }
        }
        return true;
    }

    internal void CaptureActiveTargets(
        int colorCount,
        ReadOnlySpan<GpuTextureHandle> colorHandles,
        VkTextureResource[] colorTargets,
        ReadOnlySpan<uint> colorFormats,
        ReadOnlySpan<ulong> attachmentViews,
        GpuTextureHandle depthHandle,
        VkTextureResource? depthTarget,
        uint depthFormat,
        ulong depthView,
        int arraySlice,
        int mipSlice,
        RenderPassKey baseRpKey,
        ulong baseRenderPass,
        ulong renderPass,
        ulong framebuffer,
        uint sampleBits,
        uint fbWidth,
        uint fbHeight,
        uint fbLayers,
        bool hasDepth,
        bool hasStencil)
    {
        ActiveColorCount = colorCount;
        for (int i = 0; i < colorCount; i++)
        {
            ActiveColorHandleIds[i] = colorHandles[i].Id;
            ActiveColorTargets[i] = colorTargets[i];
            ActiveColorFormats[i] = colorFormats[i];
            ActiveAttachmentViews[i] = attachmentViews[i];
        }
        if (depthTarget != null)
        {
            ActiveAttachmentViews[colorCount] = depthView;
        }
        ActiveDepthHandleId = depthHandle.Id;
        ActiveDepthTarget = depthTarget;
        ActiveDepthFormat = depthFormat;
        ActiveDepthView = depthView;
        ActiveRenderTargetArraySlice = arraySlice;
        ActiveRenderTargetMipSlice = mipSlice;
        ActiveBaseRpKey = baseRpKey;
        ActiveBaseRenderPass = baseRenderPass;
        ActiveRenderPass = renderPass;
        ActiveFramebuffer = framebuffer;
        ActiveSampleBits = sampleBits;
        ActiveFbWidth = fbWidth;
        ActiveFbHeight = fbHeight;
        ActiveFbLayers = fbLayers;
        ActiveHasDepth = hasDepth;
        ActiveHasStencil = hasStencil;
        HasActiveTargetSnapshot = true;
    }

    internal bool TryGetCompiledPipeline(VkGraphicsPipelineResource pipeline, PreviewPrimitiveTopology topology, out ulong vkPipeline)
    {
        if (ReferenceEquals(_mruCompiledPipeline, pipeline) && _mruCompiledTopology == topology)
        {
            vkPipeline = _mruCompiledVkPipeline;
            return vkPipeline != 0UL;
        }
        if (_passCompiledPipelines.Count > 0 && _passCompiledPipelines.TryGetValue((pipeline, topology), out ulong cached))
        {
            _mruCompiledPipeline = pipeline;
            _mruCompiledTopology = topology;
            _mruCompiledVkPipeline = cached;
            vkPipeline = cached;
            return true;
        }
        vkPipeline = 0UL;
        return false;
    }

    internal void CacheCompiledPipeline(VkGraphicsPipelineResource pipeline, PreviewPrimitiveTopology topology, ulong vkPipeline)
    {
        _mruCompiledPipeline = pipeline;
        _mruCompiledTopology = topology;
        _mruCompiledVkPipeline = vkPipeline;
        _passCompiledPipelines[(pipeline, topology)] = vkPipeline;
    }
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
    internal uint ShadowCullMode;
    internal bool HasShadowCullMode;
    internal uint ShadowFrontFace;
    internal bool HasShadowFrontFace;
    internal uint ShadowPrimitiveTopology;
    internal bool HasShadowPrimitiveTopology;
    internal uint ShadowDepthTestEnable;
    internal bool HasShadowDepthTestEnable;
    internal uint ShadowDepthWriteEnable;
    internal bool HasShadowDepthWriteEnable;
    internal uint ShadowDepthCompareOp;
    internal bool HasShadowDepthCompareOp;
    internal uint ShadowStencilTestEnable;
    internal bool HasShadowStencilTestEnable;
    internal uint ShadowStencilFrontFail, ShadowStencilFrontPass, ShadowStencilFrontDepthFail, ShadowStencilFrontCompare;
    internal bool HasShadowStencilOpFront;
    internal uint ShadowStencilBackFail, ShadowStencilBackPass, ShadowStencilBackDepthFail, ShadowStencilBackCompare;
    internal bool HasShadowStencilOpBack;
    internal uint ShadowDepthBiasEnable;
    internal bool HasShadowDepthBiasEnable;
    internal uint ShadowPrimitiveRestartEnable;
    internal bool HasShadowPrimitiveRestartEnable;
    internal uint ShadowRasterizerDiscardEnable;
    internal bool HasShadowRasterizerDiscardEnable;
    internal uint ShadowPolygonMode;
    internal bool HasShadowPolygonMode;
    internal uint ShadowDepthClampEnable;
    internal bool HasShadowDepthClampEnable;
    internal uint ShadowAlphaToCoverageEnable;
    internal bool HasShadowAlphaToCoverageEnable;
    internal readonly uint[] ShadowColorBlendEnables = new uint[8];
    internal int ShadowColorBlendEnableCount;
    internal readonly VkColorBlendEquationEXT[] ShadowColorBlendEquations = new VkColorBlendEquationEXT[8];
    internal int ShadowColorBlendEquationCount;
    internal readonly uint[] ShadowColorWriteMasks = new uint[8];
    internal int ShadowColorWriteMaskCount;
    internal ulong ShadowIndexBuffer, ShadowIndexOffset;
    internal uint ShadowIndexType;
    internal bool HasShadowIndex;
    internal readonly ulong[] ShadowVertexBuffers = new ulong[8];
    internal readonly ulong[] ShadowVertexOffsets = new ulong[8];
    internal int ShadowVertexCount;
    internal ulong ShadowDescriptorPipelineLayout { get; private set; }
    internal bool ShadowLayoutHasPushConstants { get; private set; }

    internal void CacheDescriptorLayout(VkGraphicsPipelineResource pipeline)
    {
        ShadowDescriptorPipelineLayout = pipeline.PipelineLayout;
        ShadowLayoutHasPushConstants = pipeline.PushConstantRanges.Length != 0;
    }
    internal ulong ShadowDescriptorPipeline;
    internal VkGraphicsPipelineResource? ShadowEdsPipeline;
    internal PreviewPrimitiveTopology ShadowEdsTopology;
    internal bool ShadowEdsHasDepth;
    internal bool ShadowEdsHasStencil;

    internal void InvalidateDescriptorBindings()
    {
        ShadowDescriptorPipelineLayout = 0;
        ShadowLayoutHasPushConstants = false;
        ShadowDescriptorSetCount = 0;
        ShadowDynamicOffsetCount = 0;
        ShadowSetStateCount = 0;
        ShadowDescriptorPipeline = 0;
    }

    internal void Reset()
    {
        HasShadowViewport = false;
        HasShadowScissor = false;
        HasShadowStencilRef = false;
        HasShadowDepthBias = false;
        HasShadowIndex = false;
        ShadowIndexBuffer = 0;
        ShadowIndexOffset = 0;
        ShadowIndexType = 0;
        ShadowVertexCount = 0;
        EndPass();
    }

    // Dynamic viewport, scissor, bias, stencil reference and geometry persist on
    // the primary command buffer across inline render passes.
    internal void EndPass()
    {
        ShadowBoundPipeline = 0;
        HasShadowCullMode = false;
        HasShadowFrontFace = false;
        HasShadowPrimitiveTopology = false;
        HasShadowDepthTestEnable = false;
        HasShadowDepthWriteEnable = false;
        HasShadowDepthCompareOp = false;
        HasShadowStencilTestEnable = false;
        HasShadowStencilOpFront = false;
        HasShadowStencilOpBack = false;
        HasShadowDepthBiasEnable = false;
        HasShadowPrimitiveRestartEnable = false;
        HasShadowRasterizerDiscardEnable = false;
        HasShadowPolygonMode = false;
        HasShadowDepthClampEnable = false;
        HasShadowAlphaToCoverageEnable = false;
        ShadowColorBlendEnableCount = 0;
        ShadowColorBlendEquationCount = 0;
        ShadowColorWriteMaskCount = 0;
        InvalidateDescriptorBindings();
        ShadowEdsPipeline = null;
        ShadowEdsHasDepth = false;
        ShadowEdsHasStencil = false;
        HasActiveTargetSnapshot = false;
        if (ActiveColorCount > 0)
        {
            Array.Clear(ActiveColorTargets, 0, ActiveColorCount);
            ActiveColorCount = 0;
        }
        ActiveDepthTarget = null;
        ActiveDepthHandleId = 0;
        _mruCompiledPipeline = null;
        _mruCompiledVkPipeline = 0UL;
        if (_passCompiledPipelines.Count > 0)
        {
            _passCompiledPipelines.Clear();
        }
    }
}
