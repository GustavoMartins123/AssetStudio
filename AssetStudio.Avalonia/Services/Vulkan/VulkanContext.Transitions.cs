using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanContext
{
    internal long ImageBarriers { get; private set; }
    internal long BufferBarriers { get; private set; }
    internal long MemoryBarriers { get; private set; }

    internal bool UsesSynchronization2 =>
        Capabilities.SupportsSynchronization2 && _dev.CmdPipelineBarrier2 != null;

    internal void TransitionImageLayout(
        nint cmd,
        ulong image,
        uint aspectMask,
        uint oldLayout,
        uint newLayout,
        uint mipLevels,
        uint layerCount,
        uint baseMipLevel = 0,
        uint baseArrayLayer = 0,
        uint srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        uint dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        bool recordedOnDedicatedCompute = false,
        bool synchronizeAccess = false)
    {
        if (!synchronizeAccess && oldLayout == newLayout && srcQueueFamilyIndex == dstQueueFamilyIndex)
        {
            return;
        }
        ImageBarriers++;

        if (UsesSynchronization2)
        {
            (ulong srcStage2, ulong srcAccess2) = LayoutToStageAccess2(oldLayout, isSource: true);
            (ulong dstStage2, ulong dstAccess2) = LayoutToStageAccess2(newLayout, isSource: false);

            var barrier2 = new VkImageMemoryBarrier2
            {
                SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                SrcStageMask = srcStage2,
                SrcAccessMask = srcAccess2,
                DstStageMask = dstStage2,
                DstAccessMask = dstAccess2,
                OldLayout = oldLayout,
                NewLayout = newLayout,
                SrcQueueFamilyIndex = srcQueueFamilyIndex,
                DstQueueFamilyIndex = dstQueueFamilyIndex,
                Image = image,
                SubresourceRange = new VkImageSubresourceRange
                {
                    AspectMask = aspectMask,
                    BaseMipLevel = baseMipLevel,
                    LevelCount = mipLevels,
                    BaseArrayLayer = baseArrayLayer,
                    LayerCount = layerCount
                }
            };
            var depInfo = new VkDependencyInfo
            {
                SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                ImageMemoryBarrierCount = 1,
                PImageMemoryBarriers = &barrier2
            };
            _dev.CmdPipelineBarrier2(cmd, &depInfo);
            return;
        }

        (uint srcStage, uint srcAccess) = LayoutToStageAccess(oldLayout, isSource: true);
        (uint dstStage, uint dstAccess) = LayoutToStageAccess(newLayout, isSource: false);
        if (recordedOnDedicatedCompute)
        {
            bool acquire = srcQueueFamilyIndex == QueueFamilyIndex;
            (srcStage, srcAccess, dstStage, dstAccess) = LegacyComputeOwnershipScopes(acquire, acquire ? newLayout : oldLayout);
        }

        var barrier = new VkImageMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = srcQueueFamilyIndex,
            DstQueueFamilyIndex = dstQueueFamilyIndex,
            Image = image,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = aspectMask,
                BaseMipLevel = baseMipLevel,
                LevelCount = mipLevels,
                BaseArrayLayer = baseArrayLayer,
                LayerCount = layerCount
            }
        };

        _dev.CmdPipelineBarrier(cmd, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
    }

    internal static (uint Source, uint SourceAccess, uint Destination, uint DestinationAccess)
        LegacyComputeOwnershipScopes(bool acquire, uint computeLayout)
    {
        uint writes = computeLayout switch
        {
            VK_IMAGE_LAYOUT_GENERAL => VK_ACCESS_SHADER_WRITE_BIT,
            VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL or VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL => 0u,
            _ => throw new ArgumentOutOfRangeException(nameof(computeLayout))
        };
        return acquire
            ? (VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, 0u, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT | writes)
            : (VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, writes, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, 0u);
    }

    internal void EmitMemoryBarrier2(
        nint cmd,
        ulong srcStageMask,
        ulong srcAccessMask,
        ulong dstStageMask,
        ulong dstAccessMask)
    {
        MemoryBarriers++;
        if (UsesSynchronization2)
        {
            var barrier = new VkMemoryBarrier2
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER_2,
                SrcStageMask = srcStageMask,
                SrcAccessMask = srcAccessMask,
                DstStageMask = dstStageMask,
                DstAccessMask = dstAccessMask
            };
            var depInfo = new VkDependencyInfo
            {
                SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                MemoryBarrierCount = 1,
                PMemoryBarriers = &barrier
            };
            _dev.CmdPipelineBarrier2(cmd, &depInfo);
            return;
        }

        var legacy = new VkMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
            SrcAccessMask = MapSync2AccessToLegacy(srcAccessMask),
            DstAccessMask = MapSync2AccessToLegacy(dstAccessMask)
        };
        _dev.CmdPipelineBarrier(
            cmd,
            MapSync2StageToLegacy(srcStageMask, isSource: true),
            MapSync2StageToLegacy(dstStageMask, isSource: false),
            0, 1, &legacy, 0, null, 0, null);
    }

    internal void EmitBufferBarrier2(
        nint cmd,
        ulong buffer,
        ulong offset,
        ulong size,
        ulong srcStageMask,
        ulong srcAccessMask,
        ulong dstStageMask,
        ulong dstAccessMask,
        uint srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        uint dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED)
    {
        BufferBarriers++;
        if (UsesSynchronization2)
        {
            var barrier = new VkBufferMemoryBarrier2
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2,
                SrcStageMask = srcStageMask,
                SrcAccessMask = srcAccessMask,
                DstStageMask = dstStageMask,
                DstAccessMask = dstAccessMask,
                SrcQueueFamilyIndex = srcQueueFamilyIndex,
                DstQueueFamilyIndex = dstQueueFamilyIndex,
                Buffer = buffer,
                Offset = offset,
                Size = size
            };
            var depInfo = new VkDependencyInfo
            {
                SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                BufferMemoryBarrierCount = 1,
                PBufferMemoryBarriers = &barrier
            };
            _dev.CmdPipelineBarrier2(cmd, &depInfo);
            return;
        }

        var legacy = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = MapSync2AccessToLegacy(srcAccessMask),
            DstAccessMask = MapSync2AccessToLegacy(dstAccessMask),
            SrcQueueFamilyIndex = srcQueueFamilyIndex,
            DstQueueFamilyIndex = dstQueueFamilyIndex,
            Buffer = buffer,
            Offset = offset,
            Size = size
        };
        _dev.CmdPipelineBarrier(
            cmd,
            MapSync2StageToLegacy(srcStageMask, isSource: true),
            MapSync2StageToLegacy(dstStageMask, isSource: false),
            0, 0, null, 1, &legacy, 0, null);
    }

    internal void RecordTransferQueueReleaseBufferBarrier(nint transferCmd, ulong buffer, ulong offset, ulong size)
    {
        if (HasDedicatedTransferQueue && _transferQueueFamilyIndex != _queueFamilyIndex)
        {
            EmitBufferBarrier2(
                transferCmd,
                buffer,
                offset,
                size,
                VK_PIPELINE_STAGE_2_COPY_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT,
                VK_PIPELINE_STAGE_2_NONE,
                VK_ACCESS_2_NONE,
                _transferQueueFamilyIndex,
                _queueFamilyIndex);
        }
    }

    internal void RecordGraphicsQueueAcquireBufferBarrier(
        nint graphicsCmd,
        ulong buffer,
        ulong offset,
        ulong size,
        ulong dstStageMask,
        ulong dstAccessMask)
    {
        if (HasDedicatedTransferQueue && _transferQueueFamilyIndex != _queueFamilyIndex)
        {
            EmitBufferBarrier2(
                graphicsCmd,
                buffer,
                offset,
                size,
                VK_PIPELINE_STAGE_2_NONE,
                VK_ACCESS_2_NONE,
                dstStageMask,
                dstAccessMask,
                _transferQueueFamilyIndex,
                _queueFamilyIndex);
        }
        else
        {
            EmitBufferBarrier2(
                graphicsCmd,
                buffer,
                offset,
                size,
                VK_PIPELINE_STAGE_2_COPY_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT,
                dstStageMask,
                dstAccessMask);
        }
    }

    internal void RecordTransferQueueReleaseImageBarrier(
        nint transferCmd,
        ulong image,
        uint aspectMask,
        uint oldLayout,
        uint newLayout,
        uint mipLevels,
        uint layerCount)
    {
        if (HasDedicatedTransferQueue && _transferQueueFamilyIndex != _queueFamilyIndex)
        {
            ImageBarriers++;
            if (UsesSynchronization2)
            {
                var barrier = new VkImageMemoryBarrier2
                {
                    SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                    SrcStageMask = VK_PIPELINE_STAGE_2_COPY_BIT,
                    SrcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT,
                    DstStageMask = VK_PIPELINE_STAGE_2_NONE,
                    DstAccessMask = VK_ACCESS_2_NONE,
                    OldLayout = oldLayout,
                    NewLayout = newLayout,
                    SrcQueueFamilyIndex = _transferQueueFamilyIndex,
                    DstQueueFamilyIndex = _queueFamilyIndex,
                    Image = image,
                    SubresourceRange = new VkImageSubresourceRange
                    {
                        AspectMask = aspectMask,
                        BaseMipLevel = 0,
                        LevelCount = mipLevels,
                        BaseArrayLayer = 0,
                        LayerCount = layerCount
                    }
                };
                var dep = new VkDependencyInfo
                {
                    SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                    ImageMemoryBarrierCount = 1,
                    PImageMemoryBarriers = &barrier
                };
                _dev.CmdPipelineBarrier2(transferCmd, &dep);
            }
            else
            {
                var legacy = new VkImageMemoryBarrier
                {
                    SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                    SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                    DstAccessMask = 0u,
                    OldLayout = oldLayout,
                    NewLayout = newLayout,
                    SrcQueueFamilyIndex = _transferQueueFamilyIndex,
                    DstQueueFamilyIndex = _queueFamilyIndex,
                    Image = image,
                    SubresourceRange = new VkImageSubresourceRange
                    {
                        AspectMask = aspectMask,
                        BaseMipLevel = 0,
                        LevelCount = mipLevels,
                        BaseArrayLayer = 0,
                        LayerCount = layerCount
                    }
                };
                _dev.CmdPipelineBarrier(transferCmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                    0, 0, null, 0, null, 1, &legacy);
            }
        }
    }

    internal void RecordGraphicsQueueAcquireImageBarrier(
        nint graphicsCmd,
        ulong image,
        uint aspectMask,
        uint oldLayout,
        uint newLayout,
        uint mipLevels,
        uint layerCount)
    {
        if (HasDedicatedTransferQueue && _transferQueueFamilyIndex != _queueFamilyIndex)
        {
            ImageBarriers++;
            if (UsesSynchronization2)
            {
                (ulong dstStage2, ulong dstAccess2) = LayoutToStageAccess2(newLayout, isSource: false);
                dstStage2 |= VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
                dstAccess2 |= VK_ACCESS_2_TRANSFER_READ_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT;
                var barrier = new VkImageMemoryBarrier2
                {
                    SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2,
                    SrcStageMask = VK_PIPELINE_STAGE_2_NONE,
                    SrcAccessMask = VK_ACCESS_2_NONE,
                    DstStageMask = dstStage2,
                    DstAccessMask = dstAccess2,
                    OldLayout = oldLayout,
                    NewLayout = newLayout,
                    SrcQueueFamilyIndex = _transferQueueFamilyIndex,
                    DstQueueFamilyIndex = _queueFamilyIndex,
                    Image = image,
                    SubresourceRange = new VkImageSubresourceRange
                    {
                        AspectMask = aspectMask,
                        BaseMipLevel = 0,
                        LevelCount = mipLevels,
                        BaseArrayLayer = 0,
                        LayerCount = layerCount
                    }
                };
                var dep = new VkDependencyInfo
                {
                    SType = VK_STRUCTURE_TYPE_DEPENDENCY_INFO,
                    ImageMemoryBarrierCount = 1,
                    PImageMemoryBarriers = &barrier
                };
                _dev.CmdPipelineBarrier2(graphicsCmd, &dep);
            }
            else
            {
                (uint dstStage, uint dstAccess) = LayoutToStageAccess(newLayout, isSource: false);
                dstStage |= VK_PIPELINE_STAGE_TRANSFER_BIT;
                dstAccess |= VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT;
                var legacy = new VkImageMemoryBarrier
                {
                    SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                    SrcAccessMask = 0u,
                    DstAccessMask = dstAccess,
                    OldLayout = oldLayout,
                    NewLayout = newLayout,
                    SrcQueueFamilyIndex = _transferQueueFamilyIndex,
                    DstQueueFamilyIndex = _queueFamilyIndex,
                    Image = image,
                    SubresourceRange = new VkImageSubresourceRange
                    {
                        AspectMask = aspectMask,
                        BaseMipLevel = 0,
                        LevelCount = mipLevels,
                        BaseArrayLayer = 0,
                        LayerCount = layerCount
                    }
                };
                _dev.CmdPipelineBarrier(graphicsCmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, dstStage,
                    0, 0, null, 0, null, 1, &legacy);
            }
        }
        else
        {
            TransitionImageLayout(graphicsCmd, image, aspectMask, oldLayout, newLayout, mipLevels, layerCount);
        }
    }

    internal static (ulong Stage, ulong Access) LayoutToStageAccess2(uint layout, bool isSource) => layout switch
    {
        VK_IMAGE_LAYOUT_UNDEFINED => (VK_PIPELINE_STAGE_2_NONE, VK_ACCESS_2_NONE),
        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL => (
            VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
            VK_ACCESS_2_TRANSFER_WRITE_BIT),
        VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL => (
            VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
            isSource ? VK_ACCESS_2_NONE : VK_ACCESS_2_TRANSFER_READ_BIT),
        VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL => (
            VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,
            isSource
                ? VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT
                : VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT),
        VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL => (
            VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,
            isSource
                ? VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT
                : VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT),
        VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL => (
            VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT |
            VK_PIPELINE_STAGE_2_PRE_RASTERIZATION_SHADERS_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
            isSource
                ? VK_ACCESS_2_NONE
                : VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_2_SHADER_SAMPLED_READ_BIT),
        VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL => (
            VK_PIPELINE_STAGE_2_PRE_RASTERIZATION_SHADERS_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
            isSource ? VK_ACCESS_2_NONE : VK_ACCESS_2_SHADER_SAMPLED_READ_BIT),
        VK_IMAGE_LAYOUT_GENERAL => (
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
            isSource
                ? VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT
                : VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT |
                  VK_ACCESS_2_SHADER_SAMPLED_READ_BIT | VK_ACCESS_2_TRANSFER_READ_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT),
        _ => (VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT, VK_ACCESS_2_MEMORY_READ_BIT | VK_ACCESS_2_MEMORY_WRITE_BIT)
    };

    internal static (uint Stage, uint Access) LayoutToStageAccess(uint layout, bool isSource) => layout switch
    {
        VK_IMAGE_LAYOUT_UNDEFINED => (VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, 0u),
        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL => (VK_PIPELINE_STAGE_TRANSFER_BIT, VK_ACCESS_TRANSFER_WRITE_BIT),
        VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL => (
            VK_PIPELINE_STAGE_TRANSFER_BIT,
            isSource ? 0u : VK_ACCESS_TRANSFER_READ_BIT),
        VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL => (
            VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
            isSource
                ? VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT
                : VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT),
        VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL => (
            VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
            isSource
                ? VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT
                : VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT),
        VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL => (
            VK_PIPELINE_STAGE_ALL_GRAPHICS_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            isSource ? 0u : VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_SHADER_READ_BIT),
        VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL => (
            VK_PIPELINE_STAGE_ALL_GRAPHICS_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            isSource ? 0u : VK_ACCESS_SHADER_READ_BIT),
        VK_IMAGE_LAYOUT_GENERAL => (
            VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
            isSource
                ? VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_WRITE_BIT
                : VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_SHADER_WRITE_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT),
        _ => (VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT)
    };

    internal static uint MapSync2StageToLegacy(ulong stage2, bool isSource)
    {
        if (stage2 == VK_PIPELINE_STAGE_2_NONE)
        {
            return isSource ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT;
        }
        uint legacy = (uint)(stage2 & 0x0001FFFFUL);
        if ((stage2 & (VK_PIPELINE_STAGE_2_COPY_BIT | VK_PIPELINE_STAGE_2_RESOLVE_BIT | VK_PIPELINE_STAGE_2_BLIT_BIT | VK_PIPELINE_STAGE_2_CLEAR_BIT)) != 0)
        {
            legacy |= VK_PIPELINE_STAGE_TRANSFER_BIT;
        }
        if ((stage2 & (VK_PIPELINE_STAGE_2_INDEX_INPUT_BIT | VK_PIPELINE_STAGE_2_VERTEX_ATTRIBUTE_INPUT_BIT)) != 0)
        {
            legacy |= VK_PIPELINE_STAGE_VERTEX_INPUT_BIT;
        }
        if ((stage2 & VK_PIPELINE_STAGE_2_PRE_RASTERIZATION_SHADERS_BIT) != 0)
        {
            legacy |= VK_PIPELINE_STAGE_ALL_GRAPHICS_BIT;
        }
        return legacy != 0u ? legacy : (isSource ? VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT : VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT);
    }

    internal static uint MapSync2AccessToLegacy(ulong access2)
    {
        uint legacy = (uint)(access2 & 0x0001FFFFUL);
        if ((access2 & (VK_ACCESS_2_SHADER_SAMPLED_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_READ_BIT)) != 0)
        {
            legacy |= VK_ACCESS_SHADER_READ_BIT;
        }
        if ((access2 & VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT) != 0)
        {
            legacy |= VK_ACCESS_SHADER_WRITE_BIT;
        }
        return legacy;
    }
}
