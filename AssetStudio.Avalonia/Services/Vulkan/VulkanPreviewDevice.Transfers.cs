using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private ulong _pendingPrePassStagingBytes;
    private ulong _cachedPrePassStreamWindowBytes;
    private ulong _cachedBarDynamicSliceLimitBytes;
    private bool _barDynamicSliceLimitInitialized;

    private ulong GetBarDynamicSliceLimitBytes()
    {
        if (_barDynamicSliceLimitInitialized)
        {
            return _cachedBarDynamicSliceLimitBytes;
        }
        ulong barBudget = 0UL;
        if (_context.TryFindBarMemoryType(uint.MaxValue, out _, out uint barHeapIndex))
        {
            barBudget = _context.GetHeapBudget(barHeapIndex).EffectiveLimit;
        }
        _cachedBarDynamicSliceLimitBytes = barBudget / 8UL;
        _barDynamicSliceLimitInitialized = true;
        return _cachedBarDynamicSliceLimitBytes;
    }

    private bool ShouldPreferBarDynamic(PreviewBufferKind kind, ulong byteSize) =>
        kind == PreviewBufferKind.Constant && byteSize <= GetBarDynamicSliceLimitBytes();

    private ulong GetPrePassStreamWindowBytes(bool refresh)
    {
        if (!refresh && _cachedPrePassStreamWindowBytes != 0UL)
        {
            return _cachedPrePassStreamWindowBytes;
        }
        uint heapCount = Math.Min(_context.MemoryProperties.MemoryHeapCount, 16u);
        ulong maxHostBudget = 0UL;
        for (uint i = 0u; i < heapCount; i++)
        {
            var snap = _context.GetHeapBudget(i);
            if (!snap.IsDeviceLocal && snap.IsHostVisible && snap.EffectiveLimit > maxHostBudget)
            {
                maxHostBudget = snap.EffectiveLimit;
            }
        }
        ulong window = Math.Max(4UL * 1024UL * 1024UL, maxHostBudget / 256UL);
        _cachedPrePassStreamWindowBytes = window;
        return window;
    }

    private void FlushPrePassStagingIfNeeded(ulong upcomingBytes)
    {
        if (_batch.IsOpen || _pendingPrePassStagingBytes == 0UL)
        {
            return;
        }
        if (!_context.HasPendingPrePassTransfers)
        {
            _pendingPrePassStagingBytes = 0UL;
            return;
        }
        if (!_context.HasDedicatedTransferQueue || !_context.UsesTimelineSync)
        {
            return;
        }
        ulong window = GetPrePassStreamWindowBytes(refresh: false);
        if (_pendingPrePassStagingBytes < window && upcomingBytes < window - _pendingPrePassStagingBytes)
        {
            return;
        }
        _context.FlushPrePassTransfersBeforeGraphics();
        _context.WaitForPendingTransferTimeline();
        int slot = _context.ActiveCommandSlot;
        if (!_context.IsSlotInFlight(slot) && !HasLiveRingBackedBufferForSlot(slot))
        {
            _uploads.Rewind(slot);
        }
        _pendingPrePassStagingBytes = 0UL;
        _ = GetPrePassStreamWindowBytes(refresh: true);
    }

    private void FlushPendingTransferQueueAcquireForBuffer(VkBufferResource buf)
    {
        if (!buf.PendingTransferQueueAcquire)
        {
            return;
        }
        _context.FlushPrePassTransfersBeforeGraphics();
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        ulong dstStage = buf.Kind switch
        {
            PreviewBufferKind.Vertex or PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT,
            _ => VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT
        };
        ulong dstAccess = buf.Kind switch
        {
            PreviewBufferKind.Vertex => VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT,
            PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_ACCESS_2_INDEX_READ_BIT,
            PreviewBufferKind.Constant => VK_ACCESS_2_UNIFORM_READ_BIT,
            _ => VK_ACCESS_2_SHADER_READ_BIT
        };
        _context.RecordGraphicsQueueAcquireBufferBarrier(cmd, buf.Buffer, 0UL, buf.AllocatedSize, dstStage, dstAccess);
        buf.PendingTransferValue = 0;
        buf.LastUsedInBatchSeq = _batch.Sequence;
        _resources.PendingTransferAcquireBuffers.Remove(buf);
    }

    private void FlushPendingTransferQueueAcquireForTexture(VkTextureResource tex)
    {
        if (!tex.PendingTransferQueueAcquire)
        {
            return;
        }
        _context.FlushPrePassTransfersBeforeGraphics();
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.RecordGraphicsQueueAcquireImageBarrier(
            cmd,
            tex.Image,
            tex.Format.AspectMask,
            tex.PendingAcquireOldLayout,
            tex.CurrentLayout,
            (uint)tex.Desc.MipLevels,
            tex.ArrayLayers);
        tex.PendingTransferValue = 0;
        tex.LastUsedInBatchSeq = _batch.Sequence;
        _resources.PendingTransferAcquireTextures.Remove(tex);
    }

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = _resources.GetTexture(source);
        var dst = _resources.GetTexture(destination);
        if (src.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForTexture(src);
        if (dst.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForTexture(dst);
        ulong pendingCompute = _compute.PendingBufferSequence;
        if (src.IsUsedByCompute(pendingCompute) || dst.IsUsedByCompute(pendingCompute))
        {
            WaitForCompute();
        }
        MaterializePendingClear(src);
        if (dst.HasPendingColorClear)
        {
            dst.HasPendingColorClear = false;
            _texturesWithPendingClear.Remove(dst);
        }
        bool doResolve = resolveMultisample || (src.SampleCountBits > VK_SAMPLE_COUNT_1_BIT && dst.SampleCountBits == VK_SAMPLE_COUNT_1_BIT);

        if (doResolve && src.SampleCountBits > VK_SAMPLE_COUNT_1_BIT && dst.SampleCountBits == VK_SAMPLE_COUNT_1_BIT)
        {
            if (src.Format.VkFormat == dst.Format.VkFormat &&
                src.Desc.Width == dst.Desc.Width &&
                src.Desc.Height == dst.Desc.Height)
            {
                var resolve = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)src.Desc.Width, Height = (uint)src.Desc.Height, Depth = 1 }
                };

                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
                _context.TransitionImageLayout(cmd, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);
                _dev.CmdResolveImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve);
                src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                src.LastUsedInBatchSeq = _batch.Sequence;
                dst.LastUsedInBatchSeq = _batch.Sequence;
                return;
            }

            // Format/size mismatch during MSAA resolve: resolve to pooled temp 1x image of src format, then blit to dst.
            var tempKey = new TempTexturePoolKey(
                src.Desc.Width,
                src.Desc.Height,
                src.Desc.Format,
                PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                SampleCount: 1);
            VkTextureResource temp = _targets.TryRentTempTexture(tempKey, IsBatchSequenceInUse, out var pooledTemp)
                ? pooledTemp
                : CreateTextureResourceInternal(
                    new PreviewTextureDesc(tempKey.Width, tempKey.Height, tempKey.Format, tempKey.Usage),
                    default,
                    default);
            try
            {
                var resolve2 = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)src.Desc.Width, Height = (uint)src.Desc.Height, Depth = 1 }
                };
                var blit = new VkImageBlit
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    SrcOffsets1 = new VkOffset3D { X = src.Desc.Width, Y = src.Desc.Height, Z = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstOffsets1 = new VkOffset3D { X = dst.Desc.Width, Y = dst.Desc.Height, Z = 1 }
                };

                nint cmd2 = EnsureBatchRecording();
                EndActiveRenderPass();
                _context.TransitionImageLayout(cmd2, src.Image, src.Format.AspectMask, src.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
                _context.TransitionImageLayout(cmd2, temp.Image, temp.Format.AspectMask, temp.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
                temp.LastUsedInBatchSeq = _batch.Sequence;
                _dev.CmdResolveImage(cmd2, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    temp.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve2);
                _context.TransitionImageLayout(cmd2, temp.Image, temp.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, 1);
                _context.TransitionImageLayout(cmd2, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);
                _dev.CmdBlitImage(cmd2, temp.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
                src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                temp.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                src.LastUsedInBatchSeq = _batch.Sequence;
                dst.LastUsedInBatchSeq = _batch.Sequence;
                _targets.ReturnTempTexture(temp);
            }
            catch
            {
                _retirement.Enqueue(new DeferredDestroyEntry
                {
                    Kind = DeferredDestroyKind.Texture,
                    LastUsedBatchSeq = temp.LastUsedInBatchSeq,
                    Texture = temp
                });
                throw;
            }
            return;
        }

        CopyOrBlitImageRegion(src, 0, 0, dst, 0, 0, Math.Min(src.ArrayLayers, dst.ArrayLayers));
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = _resources.GetTexture(source);
        var dst = _resources.GetTexture(destination);
        if (src.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForTexture(src);
        if (dst.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForTexture(dst);
        ulong pendingCompute = _compute.PendingBufferSequence;
        if (src.IsUsedByCompute(pendingCompute) || dst.IsUsedByCompute(pendingCompute))
        {
            WaitForCompute();
        }
        MaterializePendingClear(src);
        MaterializePendingClear(dst);
        CopyOrBlitImageRegion(src, (uint)sourceMip, (uint)sourceSlice, dst, (uint)destinationMip, (uint)destinationSlice, 1u);
    }

    public void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount)
    {
        if (byteCount <= 0) return;
        var src = _resources.GetComputeBuffer(srcBuffer);
        var dst = _resources.GetBuffer(dstBuffer);
        if (dst.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForBuffer(dst);
        if (srcByteOffset < 0 || dstByteOffset < 0
            || byteCount > src.ByteSize - srcByteOffset
            || (ulong)dstByteOffset > dst.AllocatedSize
            || (ulong)byteCount > dst.AllocatedSize - (ulong)dstByteOffset)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount), "Buffer copy region exceeds buffer bounds.");
        }
        ulong pendingCompute = _compute.PendingBufferSequence;
        if (src.IsUsedByCompute(pendingCompute) || IsBufferUsedByCompute(dst, pendingCompute))
        {
            WaitForCompute();
        }
        // A realigned uniform descriptor holds a copy, even if the backing did not change.
        bool redirected = dst.RingActiveBuffer != 0;
        if (redirected)
        {
            dst.RingActiveSlot = -1;
            dst.RingActiveBuffer = 0;
            dst.RingActiveOffset = 0;
            dst.RingMappedPtr = null;
            dst.RingDataBytes = 0;
            dst.RingCpuShadowLength = 0;
            _resources.RingBackedBuffers.Remove(dst);
        }
        if (redirected || dst.Kind == PreviewBufferKind.Constant)
            MarkSetsForBufferDirty(dst.Handle);
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        // Prevent WAR hazards when overwriting a destination buffer that earlier draws/dispatches in this batch are still reading.
        if (dst.LastUsedInBatchSeq == _batch.Sequence || _context.IsBatchSeqInFlight(dst.LastUsedInBatchSeq))
        {
            var preBarrier = new VkBufferMemoryBarrier
            {
                SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
                SrcAccessMask = VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_TRANSFER_WRITE_BIT,
                DstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                Buffer = dst.Buffer,
                Offset = (ulong)dstByteOffset,
                Size = (ulong)byteCount
            };
            _dev.CmdPipelineBarrier(cmd,
                VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT,
                VK_PIPELINE_STAGE_TRANSFER_BIT,
                0, 0, null, 1, &preBarrier, 0, null);
            _directBufferBarriers += 1;
            _directBarrierGroups++;
        }
        var region = new VkBufferCopy { SrcOffset = (ulong)srcByteOffset, DstOffset = (ulong)dstByteOffset, Size = (ulong)byteCount };
        _dev.CmdCopyBuffer(cmd, src.Buffer, dst.Buffer, 1, &region);
        dst.LastTransferWriteSequence = _batch.Sequence;
        var barrier = new VkBufferMemoryBarrier
        {
            SType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER,
            SrcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
            DstAccessMask = VK_ACCESS_UNIFORM_READ_BIT | VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT | VK_ACCESS_INDEX_READ_BIT | VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT,
            SrcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            DstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            Buffer = dst.Buffer,
            Offset = (ulong)dstByteOffset,
            Size = (ulong)byteCount
        };
        _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT,
            VK_PIPELINE_STAGE_VERTEX_INPUT_BIT | VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT,
            0, 0, null, 1, &barrier, 0, null);
        _directBufferBarriers += 1;
        _directBarrierGroups++;
        src.LastUsedInBatchSeq = _batch.Sequence;
        dst.LastUsedInBatchSeq = _batch.Sequence;
    }

    private static bool AreCopyCompatibleVkFormats(uint srcVkFormat, uint dstVkFormat)
    {
        if (srcVkFormat == dstVkFormat) return true;
        return (srcVkFormat, dstVkFormat) is
            (VK_FORMAT_R8G8B8A8_UNORM, VK_FORMAT_R8G8B8A8_SRGB) or (VK_FORMAT_R8G8B8A8_SRGB, VK_FORMAT_R8G8B8A8_UNORM) or
            (VK_FORMAT_B8G8R8A8_UNORM, VK_FORMAT_B8G8R8A8_SRGB) or (VK_FORMAT_B8G8R8A8_SRGB, VK_FORMAT_B8G8R8A8_UNORM) or
            (VK_FORMAT_BC1_RGBA_UNORM_BLOCK, VK_FORMAT_BC1_RGBA_SRGB_BLOCK) or (VK_FORMAT_BC1_RGBA_SRGB_BLOCK, VK_FORMAT_BC1_RGBA_UNORM_BLOCK) or
            (VK_FORMAT_BC2_UNORM_BLOCK, VK_FORMAT_BC2_SRGB_BLOCK) or (VK_FORMAT_BC2_SRGB_BLOCK, VK_FORMAT_BC2_UNORM_BLOCK) or
            (VK_FORMAT_BC3_UNORM_BLOCK, VK_FORMAT_BC3_SRGB_BLOCK) or (VK_FORMAT_BC3_SRGB_BLOCK, VK_FORMAT_BC3_UNORM_BLOCK) or
            (VK_FORMAT_BC7_UNORM_BLOCK, VK_FORMAT_BC7_SRGB_BLOCK) or (VK_FORMAT_BC7_SRGB_BLOCK, VK_FORMAT_BC7_UNORM_BLOCK);
    }

    private void CopyOrBlitImageRegion(
        VkTextureResource src,
        uint srcMip,
        uint srcSlice,
        VkTextureResource dst,
        uint dstMip,
        uint dstSlice,
        uint layerCount)
    {
        int srcW = Math.Max(1, src.Desc.Width >> (int)srcMip);
        int srcH = Math.Max(1, src.Desc.Height >> (int)srcMip);
        int srcD = Math.Max(1, (int)src.Depth >> (int)srcMip);
        int dstW = Math.Max(1, dst.Desc.Width >> (int)dstMip);
        int dstH = Math.Max(1, dst.Desc.Height >> (int)dstMip);
        int dstD = Math.Max(1, (int)dst.Depth >> (int)dstMip);

        bool canCopy = AreCopyCompatibleVkFormats(src.Format.VkFormat, dst.Format.VkFormat) &&
                       srcW == dstW && srcH == dstH && srcD == dstD &&
                       src.SampleCountBits == dst.SampleCountBits;

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
        _context.TransitionImageLayout(cmd, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);

        if (canCopy)
        {
            var copy = new VkImageCopy
            {
                SrcSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = src.Format.AspectMask,
                    MipLevel = srcMip,
                    BaseArrayLayer = srcSlice,
                    LayerCount = layerCount
                },
                DstSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = dst.Format.AspectMask,
                    MipLevel = dstMip,
                    BaseArrayLayer = dstSlice,
                    LayerCount = layerCount
                },
                Extent = new VkExtent3D { Width = (uint)srcW, Height = (uint)srcH, Depth = (uint)srcD }
            };
            _dev.CmdCopyImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
        }
        else
        {
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = src.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = srcMip,
                    BaseArrayLayer = srcSlice,
                    LayerCount = layerCount
                },
                SrcOffsets1 = new VkOffset3D { X = srcW, Y = srcH, Z = srcD },
                DstSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = dst.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = dstMip,
                    BaseArrayLayer = dstSlice,
                    LayerCount = layerCount
                },
                DstOffsets1 = new VkOffset3D { X = dstW, Y = dstH, Z = dstD }
            };
            _dev.CmdBlitImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
        }

        src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        src.LastUsedInBatchSeq = _batch.Sequence;
        dst.LastUsedInBatchSeq = _batch.Sequence;
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        int outputBytes = checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        var result = new byte[outputBytes];
        ReadPixelsInto(source, width, height, format, result);
        return result;
    }

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
    {
        var tex = _resources.GetTexture(source);
        if (tex.PendingTransferQueueAcquire) FlushPendingTransferQueueAcquireForTexture(tex);
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        MaterializePendingClear(tex);
        int outputBytes = checked(width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        if (width <= 0 || height <= 0 || width > tex.Desc.Width || height > tex.Desc.Height)
            throw new ArgumentOutOfRangeException(nameof(width), "Readback exceeds the source image.");
        if (destination.Length < outputBytes)
            throw new ArgumentException($"Destination span ({destination.Length} bytes) is smaller than required ({outputBytes} bytes).", nameof(destination));

        VkTextureResource readSource = tex;
        VkTextureResource? tempResolved = null;
        VkTextureResource? tempBlit = null;
        int readbackBytesUsed = 0;

        try
        {
            if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
            {
                var resolveKey = new TempTexturePoolKey(
                    tex.Desc.Width,
                    tex.Desc.Height,
                    tex.Desc.Format,
                    PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                    SampleCount: 1);
                tempResolved = _targets.TryRentTempTexture(resolveKey, IsBatchSequenceInUse, out var pooledResolve)
                    ? pooledResolve
                    : CreateTextureResourceInternal(
                        new PreviewTextureDesc(resolveKey.Width, resolveKey.Height, resolveKey.Format, resolveKey.Usage),
                        default,
                        default);
                var resolve = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height, Depth = 1 }
                };
                nint cmdResolve = EnsureBatchRecording();
                EndActiveRenderPass();
                tex.LastUsedInBatchSeq = _batch.Sequence;
                _context.TransitionImageLayout(cmdResolve, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
                _context.TransitionImageLayout(cmdResolve, tempResolved.Image, tempResolved.Format.AspectMask, tempResolved.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
                tempResolved.LastUsedInBatchSeq = _batch.Sequence;
                _dev.CmdResolveImage(cmdResolve, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    tempResolved.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve);
                tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                tempResolved.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                readSource = tempResolved;
            }

            if (format == PreviewTextureFormat.Rgba8Unorm && readSource.Desc.Format == PreviewTextureFormat.A8Unorm)
            {
                if (readSource.Format.UploadTransform == CpuUploadTransform.ExpandA8ToRgba8)
                {
                    CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int rgbaA8Bytes);
                    readbackBytesUsed = rgbaA8Bytes;
                    new ReadOnlySpan<byte>(_readback.Mapped, rgbaA8Bytes).CopyTo(destination);
                    return;
                }
                // Preserve A8Unorm swizzle semantics (0, 0, 0, R) on direct CPU readback.
                CopyImageToStagingBuffer(readSource, width, height, 1, VK_IMAGE_ASPECT_COLOR_BIT, out int r8Bytes);
                readbackBytesUsed = r8Bytes;
                var r8 = new ReadOnlySpan<byte>(_readback.Mapped, r8Bytes);
                destination[..outputBytes].Clear();
                for (int i = 0; i < r8.Length; i++)
                {
                    destination[i * 4 + 3] = r8[i];
                }
                return;
            }

            if (format == PreviewTextureFormat.A8Unorm
                && readSource.Desc.Format == PreviewTextureFormat.A8Unorm
                && readSource.Format.UploadTransform == CpuUploadTransform.ExpandA8ToRgba8)
            {
                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int rgbaA8Bytes);
                readbackBytesUsed = rgbaA8Bytes;
                var rgba = new ReadOnlySpan<byte>(_readback.Mapped, rgbaA8Bytes);
                for (int i = 0; i < outputBytes; i++)
                {
                    destination[i] = rgba[i * 4 + 3];
                }
                return;
            }

            if (format == PreviewTextureFormat.Depth32Float || readSource.Format.IsDepth)
            {
                if (readSource.Format.VkFormat == VK_FORMAT_D24_UNORM_S8_UINT)
                {
                    CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_DEPTH_BIT, out int rawBytes);
                    readbackBytesUsed = rawBytes;
                    var srcU32 = MemoryMarshal.Cast<byte, uint>(new ReadOnlySpan<byte>(_readback.Mapped, rawBytes));
                    var dstF32 = MemoryMarshal.Cast<byte, float>(destination[..outputBytes]);
                    for (int i = 0; i < dstF32.Length; i++)
                    {
                        dstF32[i] = (srcU32[i] & 0x00FFFFFFu) / 16777215.0f;
                    }
                    return;
                }

                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_DEPTH_BIT, out int depthBytes);
                readbackBytesUsed = depthBytes;
                new ReadOnlySpan<byte>(_readback.Mapped, depthBytes).CopyTo(destination);
                return;
            }

            if (format == PreviewTextureFormat.R32Float && readSource.Format.VkFormat == VK_FORMAT_R32_SFLOAT)
            {
                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int r32Bytes);
                readbackBytesUsed = r32Bytes;
                new ReadOnlySpan<byte>(_readback.Mapped, r32Bytes).CopyTo(destination);
                return;
            }

            if (format is PreviewTextureFormat.Rgba16Float
                    or PreviewTextureFormat.Rgba32Float
                    or PreviewTextureFormat.Rg16Float
                    or PreviewTextureFormat.R16Float
                    or PreviewTextureFormat.R11G11B10Float
                    or PreviewTextureFormat.R16Unorm
                    or PreviewTextureFormat.Rg8Unorm
                    or PreviewTextureFormat.R8Unorm
                    or PreviewTextureFormat.A8Unorm
                    or PreviewTextureFormat.Bgra8Unorm
                && readSource.Desc.Format == format
                && readSource.Format.UploadTransform == CpuUploadTransform.None)
            {
                int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
                CopyImageToStagingBuffer(readSource, width, height, bytesPerPixel, VK_IMAGE_ASPECT_COLOR_BIT, out int directBytes);
                readbackBytesUsed = directBytes;
                new ReadOnlySpan<byte>(_readback.Mapped, directBytes).CopyTo(destination);
                return;
            }

            if (format == PreviewTextureFormat.Rgba8Unorm
                && readSource.Format.VkFormat is VK_FORMAT_R8G8B8A8_UNORM or VK_FORMAT_R8G8B8A8_SRGB)
            {
                var profiler = ActiveProfiler is { IsFinalCopy: true } active ? active : null;
                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int rgbaBytes);
                readbackBytesUsed = rgbaBytes;
                long start = profiler != null ? Stopwatch.GetTimestamp() : 0;
                new ReadOnlySpan<byte>(_readback.Mapped, rgbaBytes).CopyTo(destination);
                if (profiler != null)
                {
                    profiler.CpuCopyMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                return;
            }

            if (format == PreviewTextureFormat.Rgba8Unorm
                && readSource.Format.VkFormat is VK_FORMAT_B8G8R8A8_UNORM or VK_FORMAT_B8G8R8A8_SRGB)
            {
                var profiler = ActiveProfiler is { IsFinalCopy: true } active ? active : null;
                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int bgraBytes);
                readbackBytesUsed = bgraBytes;
                long start = profiler != null ? Stopwatch.GetTimestamp() : 0;
                var srcSpan = new ReadOnlySpan<byte>(_readback.Mapped, bgraBytes);
                for (int i = 0; i < bgraBytes; i += 4)
                {
                    destination[i + 0] = srcSpan[i + 2];
                    destination[i + 1] = srcSpan[i + 1];
                    destination[i + 2] = srcSpan[i + 0];
                    destination[i + 3] = srcSpan[i + 3];
                }
                if (profiler != null)
                {
                    profiler.CpuCopyMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                return;
            }

            if (format == PreviewTextureFormat.Bgra8Unorm
                && readSource.Format.VkFormat is VK_FORMAT_B8G8R8A8_UNORM or VK_FORMAT_B8G8R8A8_SRGB)
            {
                CopyImageToStagingBuffer(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int bgraBytes);
                readbackBytesUsed = bgraBytes;
                new ReadOnlySpan<byte>(_readback.Mapped, bgraBytes).CopyTo(destination);
                return;
            }

            if (format is PreviewTextureFormat.Rgba16Float
                or PreviewTextureFormat.Rgba32Float
                or PreviewTextureFormat.Rg16Float
                or PreviewTextureFormat.R16Float
                or PreviewTextureFormat.R32Float
                or PreviewTextureFormat.R11G11B10Float
                or PreviewTextureFormat.R16Unorm)
            {
                throw new NotSupportedException($"Vulkan cannot read {readSource.Desc.Format} as {format} without an explicit conversion path.");
            }

            // General color conversion via vkCmdBlitImage to pooled temporary VK_FORMAT_R8G8B8A8_UNORM image
            var blitKey = new TempTexturePoolKey(
                width,
                height,
                PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                SampleCount: 1);
            tempBlit = _targets.TryRentTempTexture(blitKey, IsBatchSequenceInUse, out var pooledBlit)
                ? pooledBlit
                : CreateTextureResourceInternal(
                    new PreviewTextureDesc(blitKey.Width, blitKey.Height, blitKey.Format, blitKey.Usage),
                    default,
                    default);
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                SrcOffsets1 = new VkOffset3D { X = Math.Min(width, readSource.Desc.Width), Y = Math.Min(height, readSource.Desc.Height), Z = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                DstOffsets1 = new VkOffset3D { X = width, Y = height, Z = 1 }
            };
            nint cmdBlit = EnsureBatchRecording();
            EndActiveRenderPass();
            readSource.LastUsedInBatchSeq = _batch.Sequence;
            _context.TransitionImageLayout(cmdBlit, readSource.Image, readSource.Format.AspectMask, readSource.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)readSource.Desc.MipLevels, readSource.ArrayLayers);
            _context.TransitionImageLayout(cmdBlit, tempBlit.Image, VK_IMAGE_ASPECT_COLOR_BIT, tempBlit.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
            tempBlit.LastUsedInBatchSeq = _batch.Sequence;
            _dev.CmdBlitImage(cmdBlit, readSource.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                tempBlit.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
            readSource.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            tempBlit.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;

            CopyImageToStagingBuffer(tempBlit, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT, out int blitBytes);
            readbackBytesUsed = blitBytes;
            new ReadOnlySpan<byte>(_readback.Mapped, blitBytes).CopyTo(destination);
        }
        finally
        {
            if (tempBlit != null)
            {
                _targets.ReturnTempTexture(tempBlit);
            }
            if (tempResolved != null)
            {
                _targets.ReturnTempTexture(tempResolved);
            }
            // Return both intermediates before a staging resize can fail.
            if (readbackBytesUsed > 0)
            {
                _readback.RecordCompletedUse(_context, readbackBytesUsed, "vkMapMemory(ReadbackShrink)");
            }
        }
    }

    private void CopyImageToStagingBuffer(VkTextureResource src, int width, int height, int bytesPerPixel, uint aspectMask, out int byteCount)
    {
        byteCount = checked(width * height * bytesPerPixel);
        // A deferred MSAA clear can fail while creating its framebuffer. Finish those
        // allocations before recording any reference to the reusable readback buffer.
        MaterializeAllPendingClears();
        if (_readback.Capacity < byteCount)
        {
            // This staging buffer belongs exclusively to synchronous reads. Its previous copy
            // completed before returning to the caller. Record the new copy with its producer.
            _readback.EnsureCapacity(_context, byteCount, "vkMapMemory(Readback)");
        }

        var region = new VkBufferImageCopy
        {
            BufferOffset = 0,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = aspectMask,
                MipLevel = 0,
                BaseArrayLayer = 0,
                LayerCount = 1
            },
            ImageExtent = new VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 }
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        src.LastUsedInBatchSeq = _batch.Sequence;
        _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
        var profiler = ActiveProfiler is { IsFinalCopy: true } active ? active : null;
        profiler?.BeginTransfer(byteCount);
        _dev.CmdCopyImageToBuffer(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, _readback.Buffer, 1, &region);
        _context.SubmissionJournal?.RecordImageReadback(byteCount);
        profiler?.EndTransfer();
        _context.EmitBufferBarrier2(cmd, _readback.Buffer, 0, (ulong)byteCount,
            VK_PIPELINE_STAGE_2_COPY_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT,
            VK_PIPELINE_STAGE_2_HOST_BIT, VK_ACCESS_2_HOST_READ_BIT);
        src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        FlushPendingCommands();
        _readback.InvalidateAfterGpuWrite(_context, 0UL, (ulong)byteCount);
    }

    public void ReleaseReadback()
    {
        _readback.Release(_context);
        _computeReadback.Release(_context);
        _appendCounterReadback.Release(_context);
    }
}
