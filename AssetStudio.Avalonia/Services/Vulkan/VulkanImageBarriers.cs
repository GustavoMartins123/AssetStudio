using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe class VulkanImageBarriers(DeviceDispatch dev)
{
    internal long Calls { get; private set; }
    private VkImageMemoryBarrier[] _scratchImageBarriers = new VkImageMemoryBarrier[32];

    internal void Append(
        VkTextureResource tex,
        uint aspectMask,
        uint newLayout,
        ref int barrierCount,
        ref uint unionSrcStage,
        ref uint unionDstStage)
    {
        if (tex.CurrentLayout == newLayout)
        {
            return;
        }
        if (barrierCount >= _scratchImageBarriers.Length)
        {
            Array.Resize(ref _scratchImageBarriers, _scratchImageBarriers.Length * 2);
        }
        (uint srcStage, uint srcAccess) = VulkanContext.LayoutToStageAccess(tex.CurrentLayout, isSource: true);
        (uint dstStage, uint dstAccess) = VulkanContext.LayoutToStageAccess(newLayout, isSource: false);
        unionSrcStage |= srcStage;
        unionDstStage |= dstStage;
        _scratchImageBarriers[barrierCount++] = new VkImageMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = tex.CurrentLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Image = tex.Image,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = aspectMask,
                BaseMipLevel = 0,
                LevelCount = (uint)tex.Desc.MipLevels,
                BaseArrayLayer = 0,
                LayerCount = tex.ArrayLayers
            }
        };
        tex.CurrentLayout = newLayout;
    }

    internal void Flush(nint cmd, int barrierCount, uint unionSrcStage, uint unionDstStage)
    {
        if (barrierCount <= 0) return;
        fixed (VkImageMemoryBarrier* pBarriers = _scratchImageBarriers)
        {
            dev.CmdPipelineBarrier(cmd, unionSrcStage, unionDstStage, 0, 0, null, 0, null, (uint)barrierCount, pBarriers);
        }
        Calls++;
    }
}
