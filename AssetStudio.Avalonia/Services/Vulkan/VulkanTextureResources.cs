using System;
using System.Collections.Generic;
using NumericsVector4 = System.Numerics.Vector4;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed class VkTextureResource(
    ulong image,
    VulkanMemoryAllocation allocation,
    ulong sampledView,
    ulong attachmentView,
    PreviewTextureDesc desc,
    ResolvedVkFormat format,
    uint arrayLayers,
    uint depth,
    uint sampleCountBits,
    uint usage,
    VulkanExportedImageResource? exportedImage = null)
{
    public ulong Image { get; internal set; } = image;
    public VulkanMemoryAllocation Allocation { get; internal set; } = allocation;
    public ulong SampledView { get; internal set; } = sampledView;
    public ulong AttachmentView { get; internal set; } = attachmentView;
    public PreviewTextureDesc Desc { get; } = desc;
    public ResolvedVkFormat Format { get; } = format;
    public uint ArrayLayers { get; } = arrayLayers;
    public uint Depth { get; } = depth;
    public uint SampleCountBits { get; } = sampleCountBits;
    public uint Usage { get; } = usage;
    public VulkanExportedImageResource? ExportedImage { get; } = exportedImage;
    public uint CurrentLayout { get; set; } = VK_IMAGE_LAYOUT_UNDEFINED;
    public ulong LastUsedInBatchSeq { get; set; }
    public bool HasPendingColorClear { get; set; }
    public NumericsVector4 PendingColorClearValue { get; set; }
    public bool HasPendingDepthClear { get; set; }
    public float PendingDepthClearValue { get; set; }
    public bool PendingDepthClearStencil { get; set; }
    public ulong PendingTransferValue { get; set; }
    public bool PendingTransferQueueAcquire => PendingTransferValue != 0;
    public uint PendingTransferQueueFamily { get; set; }
    public uint PendingAcquireOldLayout { get; set; }
    public Dictionary<(int ArraySlice, int MipSlice), ulong>? SubresourceAttachmentViews { get; set; }
    public Dictionary<int, ulong>? SingleMipViews { get; set; }
    public GpuMemoryCategory? CategoryOverride { get; set; }
    public GpuMemoryCategory Category => CategoryOverride ?? InferCategory(Desc, ExportedImage != null);
    internal int ComputeStorageBindCount;
    private ulong _computeUseSequence;

    internal void RecordDescriptorUse(ulong graphicsSequence, ulong computeSequence)
    {
        if (computeSequence == 0)
        {
            LastUsedInBatchSeq = graphicsSequence;
            return;
        }
        _computeUseSequence = computeSequence;
    }

    internal bool IsUsedByCompute(ulong pendingSequence) =>
        pendingSequence != 0 && _computeUseSequence == pendingSequence;

    internal static GpuMemoryCategory InferCategory(in PreviewTextureDesc desc, bool isExported)
    {
        if (isExported || desc.SharedKeyedMutex)
        {
            return GpuMemoryCategory.SharedResources;
        }
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 || PreviewTextureFormatInfo.IsDepthFormat(desc.Format))
        {
            return GpuMemoryCategory.DepthBuffers;
        }
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0)
        {
            return GpuMemoryCategory.ComputeResources;
        }
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0)
        {
            return GpuMemoryCategory.RenderTargets;
        }
        return GpuMemoryCategory.Textures;
    }
}

internal sealed class VkSamplerResource(ulong sampler, PreviewSamplerDesc desc)
{
    public ulong Sampler { get; } = sampler;
    public PreviewSamplerDesc Desc { get; } = desc;
    private ulong _computeUseSequence;

    internal void RecordComputeUse(ulong computeSequence)
    {
        if (computeSequence != 0)
        {
            _computeUseSequence = computeSequence;
        }
    }

    internal bool IsUsedByCompute(ulong pendingSequence) =>
        pendingSequence != 0 && _computeUseSequence == pendingSequence;
}
