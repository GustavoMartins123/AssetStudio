using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe class VulkanImageBarriers(DeviceDispatch dev)
{
    internal long Calls { get; private set; }
    internal long Images { get; private set; }
    private VkImageMemoryBarrier[] _scratchImageBarriers = new VkImageMemoryBarrier[32];
    private VkImageMemoryBarrier2[] _scratchImageBarriers2 = new VkImageMemoryBarrier2[32];

    internal void Append(
        VkTextureResource tex,
        uint aspectMask,
        uint newLayout,
        ref int barrierCount,
        ref uint unionSrcStage,
        ref uint unionDstStage,
        bool synchronizeAccess = false)
    {
        if (!synchronizeAccess && tex.CurrentLayout == newLayout)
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
        Images += barrierCount;
    }

    internal void Append2(
        VkTextureResource tex,
        uint aspectMask,
        uint newLayout,
        ref int barrierCount,
        ulong? dstStageOverride = null,
        ulong? dstAccessOverride = null,
        bool synchronizeAccess = false)
    {
        if (!synchronizeAccess && tex.CurrentLayout == newLayout)
        {
            return;
        }
        if (barrierCount >= _scratchImageBarriers2.Length)
        {
            Array.Resize(ref _scratchImageBarriers2, _scratchImageBarriers2.Length * 2);
        }
        (ulong srcStage, ulong srcAccess) = VulkanContext.LayoutToStageAccess2(tex.CurrentLayout, isSource: true);
        (ulong dstStage, ulong dstAccess) = dstStageOverride.HasValue
            ? (dstStageOverride.Value, dstAccessOverride ?? VK_ACCESS_2_NONE)
            : VulkanContext.LayoutToStageAccess2(newLayout, isSource: false);
        _scratchImageBarriers2[barrierCount++] = new VkImageMemoryBarrier2
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
            SrcStageMask = srcStage,
            SrcAccessMask = srcAccess,
            DstStageMask = dstStage,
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

    internal void Append2Qfot(
        VkTextureResource tex,
        uint aspectMask,
        uint oldLayout,
        uint newLayout,
        ulong srcStageMask,
        ulong srcAccessMask,
        ulong dstStageMask,
        ulong dstAccessMask,
        uint srcQueueFamilyIndex,
        uint dstQueueFamilyIndex,
        ref int barrierCount)
    {
        if (barrierCount >= _scratchImageBarriers2.Length)
        {
            Array.Resize(ref _scratchImageBarriers2, _scratchImageBarriers2.Length * 2);
        }
        _scratchImageBarriers2[barrierCount++] = new VkImageMemoryBarrier2
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
            SrcStageMask = srcStageMask,
            SrcAccessMask = srcAccessMask,
            DstStageMask = dstStageMask,
            DstAccessMask = dstAccessMask,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = srcQueueFamilyIndex,
            DstQueueFamilyIndex = dstQueueFamilyIndex,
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
    }

    internal void Flush2(nint cmd, int barrierCount)
    {
        if (barrierCount <= 0) return;
        fixed (VkImageMemoryBarrier2* pBarriers = _scratchImageBarriers2)
        {
            var depInfo = new VkDependencyInfo
            {
                SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                ImageMemoryBarrierCount = (uint)barrierCount,
                PImageMemoryBarriers = pBarriers
            };
            dev.CmdPipelineBarrier2(cmd, &depInfo);
        }
        Calls++;
        Images += barrierCount;
    }
}
