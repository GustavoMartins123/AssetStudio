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
    public Dictionary<(int ArraySlice, int MipSlice), ulong>? SubresourceAttachmentViews { get; set; }
    public Dictionary<int, ulong>? SingleMipViews { get; set; }
}

internal sealed record VkSamplerResource(ulong Sampler, PreviewSamplerDesc Desc);
