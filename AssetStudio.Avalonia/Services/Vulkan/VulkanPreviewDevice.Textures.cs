using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanPipelineState;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanTextureFormats;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        ActiveProfiler?.RecordUpload(initialData.Length);
        var res = CreateTextureResourceInternal(desc, initialData, subresources);
        int id = _resources.NextHandleId++;
        _resources.Textures.Add(id, res);
        return new GpuTextureHandle(id);
    }

    private VkTextureResource CreateTextureResourceInternal(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources,
        PreviewZeroCopyHandleType? zeroCopyHandleTypeOverride = null)
    {
        if (desc.Width <= 0 || desc.Height <= 0 || desc.MipLevels <= 0 || desc.ArraySize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(desc), "Invalid texture dimensions.");
        }
        if (desc.Dimension == ShaderPreviewTextureDimension.TextureCubeArray && (desc.ArraySize < 6 || desc.ArraySize % 6 != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(desc),
                $"TextureCubeArray requires ArraySize >= 6 and divisible by 6 (got {desc.ArraySize}).");
        }

        PreviewTextureFormat effectiveFormat = desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm
            ? PreviewTextureFormat.Bgra8Unorm
            : desc.Format;
        ResolvedVkFormat fmt = _formats.ResolveTextureFormat(effectiveFormat, desc.Srgb, desc.Dimension, desc.IncludeStencil);
        bool isRenderTargetMipTarget = desc.Usage.HasFlag(PreviewTextureUsage.RenderTarget)
            && desc.Dimension is ShaderPreviewTextureDimension.Texture2D
                or ShaderPreviewTextureDimension.Texture3D
                or ShaderPreviewTextureDimension.Cube
                or ShaderPreviewTextureDimension.TextureCubeArray
                or ShaderPreviewTextureDimension.Texture2DArray;
        bool generateMips = desc.GenerateMips
            && desc.SampleCount <= 1
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1 || (desc.Dimension == ShaderPreviewTextureDimension.Texture3D && desc.Depth > 1))
            && !fmt.IsCompressed
            && !fmt.IsDepth
            && ((desc.Dimension == ShaderPreviewTextureDimension.Texture2D
                    && effectiveFormat is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm)
                || isRenderTargetMipTarget);
        int effectiveMipLevels = generateMips
            ? desc.Dimension == ShaderPreviewTextureDimension.Texture3D
                ? PreviewTextureFormatInfo.ComputeFullMipCount(Math.Max(desc.Width, Math.Max(desc.Height, Math.Max(1, desc.Depth))), 1)
                : PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height)
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = generateMips
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        uint sampleBits = MapSampleCount(desc.SampleCount);
        uint imageType = desc.Dimension == ShaderPreviewTextureDimension.Texture3D ? VK_IMAGE_TYPE_3D : VK_IMAGE_TYPE_2D;
        uint arrayLayers = desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Cube => 6u,
            ShaderPreviewTextureDimension.TextureCubeArray => (uint)desc.ArraySize,
            ShaderPreviewTextureDimension.Texture2DArray => (uint)desc.ArraySize,
            _ => 1u
        };
        uint depth = desc.Dimension == ShaderPreviewTextureDimension.Texture3D ? (uint)Math.Max(1, desc.Depth) : 1u;
        uint createFlags = desc.Dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray
            ? VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT : 0u;

        _context.QueryFormatFeatures(fmt.VkFormat, out var formatProps);
        uint optFeatures = formatProps.OptimalTilingFeatures;
        const uint linearBlit = VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK_FORMAT_FEATURE_BLIT_DST_BIT |
            VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT;
        if (generateMips && (desc.Usage & PreviewTextureUsage.RenderTarget) != 0 && (optFeatures & linearBlit) != linearBlit)
            throw new NotSupportedException($"Vulkan cannot filter render target mipmaps for {effectiveFormat}.");

        uint usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
        if ((optFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT) != 0)
        {
            usage |= VK_IMAGE_USAGE_SAMPLED_BIT;
        }
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ||
            (!fmt.IsDepth && !fmt.IsCompressed && (optFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) != 0))
        {
            if ((optFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) != 0)
            {
                usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
            }
        }
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 || fmt.IsDepth)
        {
            if ((optFeatures & VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT) != 0)
            {
                usage |= VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT;
            }
        }
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 &&
            (optFeatures & VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT) != 0)
        {
            usage |= VK_IMAGE_USAGE_STORAGE_BIT;
        }

        var imgInfo = new VkImageCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            Flags = createFlags,
            ImageType = imageType,
            Format = fmt.VkFormat,
            Extent = new VkExtent3D { Width = (uint)desc.Width, Height = (uint)desc.Height, Depth = depth },
            MipLevels = (uint)effectiveMipLevels,
            ArrayLayers = arrayLayers,
            Samples = sampleBits,
            Tiling = VK_IMAGE_TILING_OPTIMAL,
            Usage = usage,
            SharingMode = VK_SHARING_MODE_EXCLUSIVE,
            InitialLayout = VK_IMAGE_LAYOUT_UNDEFINED
        };

        ulong image;
        VulkanMemoryAllocation memoryAlloc = default;
        VulkanExportedImageResource? exportedImage = null;
        bool createExportable = desc.SharedKeyedMutex
            && _caps.SupportsZeroCopyPresentation
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && desc.SampleCount <= 1
            && effectiveMipLevels == 1
            && !fmt.IsDepth
            && !fmt.IsCompressed;

        if (createExportable)
        {
            exportedImage = VulkanZeroCopyInterop.CreateExportableImage(
                _context,
                imgInfo,
                desc.Width,
                desc.Height,
                effectiveFormat,
                zeroCopyHandleTypeOverride);
            image = exportedImage.Image;
            memoryAlloc = new VulkanMemoryAllocation(exportedImage.Memory, 0UL, exportedImage.AllocationSize, exportedImage.MemoryTypeIndex, null, null, isDedicated: true);
        }
        else
        {
            _context.CreateImageSuballocated(imgInfo, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out image, out memoryAlloc);
        }

        ulong sampledView = 0;
        ulong attachmentView = 0;
        try
        {
            uint viewType = desc.Dimension switch
            {
                ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
                ShaderPreviewTextureDimension.Cube => VK_IMAGE_VIEW_TYPE_CUBE,
                ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_CUBE_ARRAY,
                ShaderPreviewTextureDimension.Texture2DArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                _ => VK_IMAGE_VIEW_TYPE_2D
            };

            bool useA8ViewSwizzle = desc.Format == PreviewTextureFormat.A8Unorm
                && fmt.UploadTransform == CpuUploadTransform.None
                && _caps.SupportsImageViewFormatSwizzle;
            VkComponentMapping swizzle = useA8ViewSwizzle
                ? new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_ZERO,
                    G = VK_COMPONENT_SWIZZLE_ZERO,
                    B = VK_COMPONENT_SWIZZLE_ZERO,
                    A = VK_COMPONENT_SWIZZLE_R
                }
                : new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_IDENTITY,
                    G = VK_COMPONENT_SWIZZLE_IDENTITY,
                    B = VK_COMPONENT_SWIZZLE_IDENTITY,
                    A = VK_COMPONENT_SWIZZLE_IDENTITY
                };

            uint sampledAspect = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
            sampledView = CreateImageViewInternal(image, viewType, fmt.VkFormat, swizzle, sampledAspect, 0, (uint)effectiveMipLevels, 0, arrayLayers);

            // Attachment/storage views must have IDENTITY swizzle per Vulkan specification, single mip level,
            // and include stencil aspect for depth-stencil attachments while keeping 3D images as VK_IMAGE_VIEW_TYPE_3D.
            uint attachAspect = fmt.AspectMask;
            if (useA8ViewSwizzle || attachAspect != sampledAspect || effectiveMipLevels > 1)
            {
                var identity = new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_IDENTITY,
                    G = VK_COMPONENT_SWIZZLE_IDENTITY,
                    B = VK_COMPONENT_SWIZZLE_IDENTITY,
                    A = VK_COMPONENT_SWIZZLE_IDENTITY
                };
                uint attachViewType = desc.Dimension switch
                {
                    ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
                    ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                    _ => VK_IMAGE_VIEW_TYPE_2D
                };
                uint attachLayers = desc.Dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray ? arrayLayers : 1u;
                attachmentView = CreateImageViewInternal(image, attachViewType, fmt.VkFormat, identity, attachAspect, 0, 1, 0, attachLayers);
            }
            else
            {
                attachmentView = sampledView;
            }

            var res = new VkTextureResource(image, memoryAlloc, sampledView, attachmentView, effectiveDesc, fmt, arrayLayers, depth, sampleBits, usage, exportedImage);

            if (!initialData.IsEmpty)
            {
                UploadInitialTextureData(res, initialData, subresources);
            }
            else
            {
                uint initialTargetLayout = (usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                    ? VK_IMAGE_LAYOUT_GENERAL
                    : fmt.IsDepth
                        ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
                        : (desc.Usage & PreviewTextureUsage.RenderTarget) != 0
                            ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
                            : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

                // Record initial layout transition directly onto the active batch command buffer (zero ExecuteOneShot stall).
                // Keep CurrentLayout = UNDEFINED until first use when no batch is open so tests that inspect stats immediately
                // after CreateTexture see 0 submissions; only record immediately if a batch is already open.
                if (_batch.IsOpen)
                {
                    EndActiveRenderPass();
                    _context.TransitionImageLayout(_batch.Command, image, fmt.AspectMask, VK_IMAGE_LAYOUT_UNDEFINED,
                        initialTargetLayout, (uint)effectiveMipLevels, arrayLayers);
                    res.CurrentLayout = initialTargetLayout;
                    res.LastUsedInBatchSeq = _batch.Sequence;
                }
            }

            return res;
        }
        catch
        {
            if (attachmentView != 0 && attachmentView != sampledView) _dev.DestroyImageView(_context.Device, attachmentView, null);
            if (sampledView != 0) _dev.DestroyImageView(_context.Device, sampledView, null);
            exportedImage?.DestroySyncObjects(_context);
            _dev.DestroyImage(_context.Device, image, null);
            if (exportedImage != null)
            {
                if (memoryAlloc.Memory != 0)
                {
                    _context.MemoryAllocator.UnregisterExternalAllocation(memoryAlloc.Memory);
                    _dev.FreeMemory(_context.Device, memoryAlloc.Memory, null);
                }
            }
            else if (memoryAlloc.IsValid)
            {
                _context.FreeSuballocation(memoryAlloc);
            }
            throw;
        }
    }

    private ulong CreateImageViewInternal(
        ulong image,
        uint viewType,
        uint format,
        VkComponentMapping components,
        uint aspectMask,
        uint baseMipLevel,
        uint levelCount,
        uint baseArrayLayer,
        uint layerCount)
    {
        var viewInfo = new VkImageViewCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
            Image = image,
            ViewType = viewType,
            Format = format,
            Components = components,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = aspectMask,
                BaseMipLevel = baseMipLevel,
                LevelCount = levelCount,
                BaseArrayLayer = baseArrayLayer,
                LayerCount = layerCount
            }
        };
        ulong view = 0;
        CheckResult(_dev.CreateImageView(_context.Device, &viewInfo, null, &view), "vkCreateImageView");
        return view;
    }

    private void UploadInitialTextureData(VkTextureResource tex, ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        var desc = tex.Desc;
        var fmt = tex.Format;
        int mips = desc.MipLevels;
        int layers = (int)tex.ArrayLayers;

        var uploadCount = 0;
        ulong totalStagingBytes = 0;
        bool use3d = desc.Dimension == ShaderPreviewTextureDimension.Texture3D;
        bool useGeneratedMips = !use3d
            && desc.GenerateMips
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && mips > 1
            && (subresources.IsEmpty || subresources.Length == 1)
            && (desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm);
        bool useBlitGeneratedMips = !use3d
            && !useGeneratedMips
            && desc.GenerateMips
            && mips > 1
            && desc.Usage.HasFlag(PreviewTextureUsage.RenderTarget)
            && desc.Dimension is ShaderPreviewTextureDimension.Texture2D
                or ShaderPreviewTextureDimension.Cube
                or ShaderPreviewTextureDimension.TextureCubeArray
                or ShaderPreviewTextureDimension.Texture2DArray;
        if (useBlitGeneratedMips)
        {
            _context.QueryFormatFeatures(fmt.VkFormat, out var formatProps);
            const uint linearBlit = VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK_FORMAT_FEATURE_BLIT_DST_BIT |
                VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT;
            if ((formatProps.OptimalTilingFeatures & linearBlit) != linearBlit)
                throw new NotSupportedException($"Vulkan cannot filter render target mipmaps for {desc.Format}.");
        }
        int blitSubStride = subresources.IsEmpty
            ? 0
            : (subresources.Length == layers ? 1 : (subresources.Length % layers == 0 ? subresources.Length / layers : 1));

        if (use3d)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                int d = Math.Max(1, desc.Depth >> mip);
                ReadOnlySpan<byte> mipSlice = GetSubresourceSlice(initialData, subresources, mip);
                if (mipSlice.IsEmpty) continue;
                int byteCount = GetPreparedByteCount3D(fmt, mipSlice, w, h, d);
                totalStagingBytes = AlignUp(totalStagingBytes, 16UL) + (ulong)byteCount;
                uploadCount++;
            }
        }
        else if (useGeneratedMips)
        {
            ReadOnlySpan<byte> mip0Slice = GetSubresourceSlice(initialData, subresources, 0);
            if (!mip0Slice.IsEmpty)
            {
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    totalStagingBytes = AlignUp(totalStagingBytes, 16UL) + (ulong)checked(w * h * 4);
                }
                uploadCount = mips;
            }
        }
        else if (useBlitGeneratedMips)
        {
            for (int layer = 0; layer < layers; layer++)
            {
                if (subresources.IsEmpty && layer > 0) continue;
                int subIndex = subresources.IsEmpty ? 0 : layer * blitSubStride;
                if (!subresources.IsEmpty && (uint)subIndex >= (uint)subresources.Length) continue;
                ReadOnlySpan<byte> slice = GetSubresourceSlice(initialData, subresources, subIndex);
                if (slice.IsEmpty) continue;
                int byteCount = GetPreparedByteCount2D(fmt, slice, desc.Width, desc.Height);
                totalStagingBytes = AlignUp(totalStagingBytes, 16UL) + (ulong)byteCount;
                uploadCount++;
            }
        }
        else
        {
            for (int layer = 0; layer < layers; layer++)
            {
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    int subIndex = layer * mips + mip;
                    ReadOnlySpan<byte> slice = GetSubresourceSlice(initialData, subresources, subIndex);
                    if (slice.IsEmpty) continue;
                    int byteCount = GetPreparedByteCount2D(fmt, slice, w, h);
                    totalStagingBytes = AlignUp(totalStagingBytes, 16UL) + (ulong)byteCount;
                    uploadCount++;
                }
            }
        }

        if (uploadCount == 0 || totalStagingBytes == 0)
        {
            return;
        }

        bool usePrePassTransfer = !useBlitGeneratedMips
            && (desc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) == 0
            && _context.HasDedicatedTransferQueue
            && _context.UsesTimelineSync
            && _context.TransferQueueFamilyIndex != _context.QueueFamilyIndex;
        if (usePrePassTransfer)
        {
            FlushPrePassStagingIfNeeded(totalStagingBytes);
        }
        var stage = _uploads.Allocate(totalStagingBytes, 16UL, preferBarDynamic: false);
        VkBufferImageCopy[]? rentedRegions = uploadCount > 32 ? ArrayPool<VkBufferImageCopy>.Shared.Rent(uploadCount) : null;
        Span<VkBufferImageCopy> regions = rentedRegions != null
            ? rentedRegions.AsSpan(0, uploadCount)
            : stackalloc VkBufferImageCopy[uploadCount];
        try
        {
            ulong cursor = 0;
            int regionIndex = 0;
            if (use3d)
            {
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    int d = Math.Max(1, desc.Depth >> mip);
                    ReadOnlySpan<byte> mipSlice = GetSubresourceSlice(initialData, subresources, mip);
                    if (mipSlice.IsEmpty) continue;

                    int byteCount = GetPreparedByteCount3D(fmt, mipSlice, w, h, d);
                    ulong alignedOffset = AlignUp(cursor, 16UL);
                    PrepareUploadBytes3DInto(desc.Format, fmt, mipSlice, w, h, d,
                        new Span<byte>((byte*)stage.MappedPtr + alignedOffset, byteCount));
                    regions[regionIndex++] = new VkBufferImageCopy
                    {
                        BufferOffset = stage.Offset + alignedOffset,
                        BufferRowLength = 0,
                        BufferImageHeight = 0,
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                            MipLevel = (uint)mip,
                            BaseArrayLayer = 0,
                            LayerCount = 1
                        },
                        ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = (uint)d }
                    };
                    cursor = alignedOffset + (ulong)byteCount;
                }
            }
            else if (useGeneratedMips)
            {
                ReadOnlySpan<byte> mip0Slice = GetSubresourceSlice(initialData, subresources, 0);
                int tightRowBytes = checked(desc.Width * 4);
                int srcRowPitch = !subresources.IsEmpty && subresources[0].RowPitch > tightRowBytes
                    ? subresources[0].RowPitch
                    : tightRowBytes;
                int mip0Bytes = checked(tightRowBytes * desc.Height);
                byte[]? rentedMip0 = null;
                try
                {
                    ReadOnlySpan<byte> mip0Tight;
                    if (srcRowPitch <= tightRowBytes && mip0Slice.Length >= mip0Bytes)
                    {
                        mip0Tight = mip0Slice[..mip0Bytes];
                    }
                    else
                    {
                        rentedMip0 = BigArrayPool<byte>.Shared.Rent(mip0Bytes);
                        PackTight2DInto(mip0Slice, desc.Width, desc.Height, 4, srcRowPitch, rentedMip0.AsSpan(0, mip0Bytes));
                        mip0Tight = rentedMip0.AsSpan(0, mip0Bytes);
                    }
                    UploadGeneratedRgba8MipChainToStaging(mip0Tight, desc.Width, desc.Height, mips, desc.Srgb, arraySlice: 0,
                        stage, regions, ref regionIndex);
                }
                finally
                {
                    if (rentedMip0 != null)
                    {
                        BigArrayPool<byte>.Shared.Return(rentedMip0);
                    }
                }
            }
            else if (useBlitGeneratedMips)
            {
                for (int layer = 0; layer < layers; layer++)
                {
                    if (subresources.IsEmpty && layer > 0) continue;
                    int subIndex = subresources.IsEmpty ? 0 : layer * blitSubStride;
                    if (!subresources.IsEmpty && (uint)subIndex >= (uint)subresources.Length) continue;
                    ReadOnlySpan<byte> slice = GetSubresourceSlice(initialData, subresources, subIndex);
                    if (slice.IsEmpty) continue;

                    int byteCount = GetPreparedByteCount2D(fmt, slice, desc.Width, desc.Height);
                    ulong alignedOffset = AlignUp(cursor, 16UL);
                    PrepareUploadBytes2DInto(desc.Format, fmt, slice, desc.Width, desc.Height,
                        new Span<byte>((byte*)stage.MappedPtr + alignedOffset, byteCount));
                    regions[regionIndex++] = new VkBufferImageCopy
                    {
                        BufferOffset = stage.Offset + alignedOffset,
                        BufferRowLength = 0,
                        BufferImageHeight = 0,
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = fmt.AspectMask,
                            MipLevel = 0,
                            BaseArrayLayer = (uint)layer,
                            LayerCount = 1
                        },
                        ImageExtent = new VkExtent3D { Width = (uint)desc.Width, Height = (uint)desc.Height, Depth = 1 }
                    };
                    cursor = alignedOffset + (ulong)byteCount;
                }
            }
            else
            {
                for (int layer = 0; layer < layers; layer++)
                {
                    for (int mip = 0; mip < mips; mip++)
                    {
                        int w = Math.Max(1, desc.Width >> mip);
                        int h = Math.Max(1, desc.Height >> mip);
                        int subIndex = layer * mips + mip;
                        ReadOnlySpan<byte> slice = GetSubresourceSlice(initialData, subresources, subIndex);
                        if (slice.IsEmpty) continue;

                        int byteCount = GetPreparedByteCount2D(fmt, slice, w, h);
                        ulong alignedOffset = AlignUp(cursor, 16UL);
                        PrepareUploadBytes2DInto(desc.Format, fmt, slice, w, h,
                            new Span<byte>((byte*)stage.MappedPtr + alignedOffset, byteCount));
                        regions[regionIndex++] = new VkBufferImageCopy
                        {
                            BufferOffset = stage.Offset + alignedOffset,
                            BufferRowLength = 0,
                            BufferImageHeight = 0,
                            ImageSubresource = new VkImageSubresourceLayers
                            {
                                AspectMask = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                                MipLevel = (uint)mip,
                                BaseArrayLayer = (uint)layer,
                                LayerCount = 1
                            },
                            ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
                        };
                        cursor = alignedOffset + (ulong)byteCount;
                    }
                }
            }

            uint finalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                ? VK_IMAGE_LAYOUT_GENERAL
                : fmt.IsDepth
                    ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                    : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            if (usePrePassTransfer)
            {
                nint xferCmd = BeginPrePassTransferCommandBuffer();
                _context.TransitionImageLayout(xferCmd, tex.Image, fmt.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
                fixed (VkBufferImageCopy* pRegions = regions)
                {
                    _dev.CmdCopyBufferToImage(xferCmd, stage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        (uint)regionIndex, pRegions);
                }
                _context.RecordTransferQueueReleaseImageBarrier(
                    xferCmd,
                    tex.Image,
                    fmt.AspectMask,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    finalLayout,
                    (uint)mips,
                    tex.ArrayLayers);
                _pendingPrePassStagingBytes += totalStagingBytes;
                tex.PendingTransferValue = _context.RecordingTransferValue;
                tex.PendingTransferQueueFamily = _context.TransferQueueFamilyIndex;
                tex.PendingAcquireOldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                tex.CurrentLayout = finalLayout;
                _resources.PendingTransferAcquireTextures.Add(tex);
            }
            else
            {
                nint cmd = EnsureBatchRecording();
                EndActiveRenderPass();
                _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
                fixed (VkBufferImageCopy* pRegions = regions)
                {
                    _dev.CmdCopyBufferToImage(cmd, stage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        (uint)regionIndex, pRegions);
                }
                if (useBlitGeneratedMips)
                {
                    RecordBlitMipChain(cmd, tex.Image, desc.Width, desc.Height, (int)tex.Depth, (uint)mips, tex.ArrayLayers,
                        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
                    _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                        finalLayout, (uint)mips, tex.ArrayLayers);
                }
                else
                {
                    _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        finalLayout, (uint)mips, tex.ArrayLayers);
                }
                tex.CurrentLayout = finalLayout;
                tex.LastUsedInBatchSeq = _batch.Sequence;
            }
        }
        finally
        {
            if (rentedRegions != null)
            {
                ArrayPool<VkBufferImageCopy>.Shared.Return(rentedRegions);
            }
        }
    }

    private static void UploadGeneratedRgba8MipChainToStaging(
        ReadOnlySpan<byte> mip0,
        int width,
        int height,
        int mips,
        bool srgb,
        int arraySlice,
        UploadRingSlice stage,
        Span<VkBufferImageCopy> regions,
        ref int regionIndex)
    {
        ulong cursor = 0;
        mip0.CopyTo(new Span<byte>((byte*)stage.MappedPtr, mip0.Length));
        regions[regionIndex++] = new VkBufferImageCopy
        {
            BufferOffset = stage.Offset,
            BufferRowLength = 0,
            BufferImageHeight = 0,
            ImageSubresource = new VkImageSubresourceLayers
            {
                AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                MipLevel = 0,
                BaseArrayLayer = (uint)arraySlice,
                LayerCount = 1
            },
            ImageExtent = new VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 }
        };
        cursor = (ulong)mip0.Length;

        if (mips <= 1)
        {
            return;
        }

        int prevW = width;
        int prevH = height;
        int mip1W = Math.Max(1, prevW >> 1);
        int mip1H = Math.Max(1, prevH >> 1);
        int mip1Bytes = checked(mip1W * mip1H * 4);
        int mip2Bytes = mips > 2 ? checked(Math.Max(1, mip1W >> 1) * Math.Max(1, mip1H >> 1) * 4) : 0;

        byte[] scratchA = BigArrayPool<byte>.Shared.Rent(mip1Bytes);
        byte[]? scratchB = mip2Bytes > 0 ? BigArrayPool<byte>.Shared.Rent(mip2Bytes) : null;
        try
        {
            byte[]? prevPooled = null;
            int prevLen = mip0.Length;
            for (int mip = 1; mip < mips; mip++)
            {
                int nextW = Math.Max(1, prevW >> 1);
                int nextH = Math.Max(1, prevH >> 1);
                int nextLen = checked(nextW * nextH * 4);
                byte[] nextBuf = ReferenceEquals(prevPooled, scratchA) ? scratchB! : scratchA;
                ReadOnlySpan<byte> prevSpan = prevPooled != null ? prevPooled.AsSpan(0, prevLen) : mip0;
                Span<byte> nextSpan = nextBuf.AsSpan(0, nextLen);

                GenerateRgba8MipLevel(prevSpan, prevW, prevH, nextSpan, nextW, nextH, srgb);

                ulong alignedOffset = AlignUp(cursor, 16UL);
                nextSpan.CopyTo(new Span<byte>((byte*)stage.MappedPtr + alignedOffset, nextLen));
                regions[regionIndex++] = new VkBufferImageCopy
                {
                    BufferOffset = stage.Offset + alignedOffset,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = (uint)mip,
                        BaseArrayLayer = (uint)arraySlice,
                        LayerCount = 1
                    },
                    ImageExtent = new VkExtent3D { Width = (uint)nextW, Height = (uint)nextH, Depth = 1 }
                };
                cursor = alignedOffset + (ulong)nextLen;

                prevPooled = nextBuf;
                prevLen = nextLen;
                prevW = nextW;
                prevH = nextH;
            }
        }
        finally
        {
            BigArrayPool<byte>.Shared.Return(scratchA);
            if (scratchB != null)
            {
                BigArrayPool<byte>.Shared.Return(scratchB);
            }
        }
    }

    private void RecordBlitMipChain(
        nint cmd,
        ulong image,
        int baseWidth,
        int baseHeight,
        int baseDepth,
        uint mipCount,
        uint layers,
        uint mip0Layout,
        uint restLayout)
    {
        const uint aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        if (mip0Layout != VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL)
        {
            _context.TransitionImageLayout(cmd, image, aspect, mip0Layout,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, layers);
        }
        if (mipCount > 1 && restLayout != VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL)
        {
            _context.TransitionImageLayout(cmd, image, aspect, restLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, mipCount - 1, layers, baseMipLevel: 1);
        }
        int width = baseWidth, height = baseHeight, depth = Math.Max(1, baseDepth);
        for (uint level = 1; level < mipCount; level++)
        {
            int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2), d = Math.Max(1, depth / 2);
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = level - 1, BaseArrayLayer = 0, LayerCount = layers },
                SrcOffsets1 = new VkOffset3D { X = width, Y = height, Z = depth },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = level, BaseArrayLayer = 0, LayerCount = layers },
                DstOffsets1 = new VkOffset3D { X = w, Y = h, Z = d }
            };
            _dev.CmdBlitImage(cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_LINEAR);
            _context.TransitionImageLayout(cmd, image, aspect, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, layers, baseMipLevel: level);
            width = w;
            height = h;
            depth = d;
        }
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        var tex = _resources.GetTexture(texture);
        if (!tex.Desc.GenerateMips || tex.Desc.MipLevels <= 1 ||
            tex.Desc.Dimension is not (ShaderPreviewTextureDimension.Texture2D
                or ShaderPreviewTextureDimension.Texture3D
                or ShaderPreviewTextureDimension.Cube
                or ShaderPreviewTextureDimension.TextureCubeArray
                or ShaderPreviewTextureDimension.Texture2DArray) ||
            tex.Format.IsCompressed || tex.Format.IsDepth || tex.SampleCountBits != VK_SAMPLE_COUNT_1_BIT ||
            (tex.Desc.Usage & PreviewTextureUsage.RenderTarget) == 0)
            throw new InvalidOperationException("The Vulkan render target has no mip chain.");
        _context.QueryFormatFeatures(tex.Format.VkFormat, out var formatProps);
        const uint linearBlit = VK_FORMAT_FEATURE_BLIT_SRC_BIT | VK_FORMAT_FEATURE_BLIT_DST_BIT |
            VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT;
        if ((formatProps.OptimalTilingFeatures & linearBlit) != linearBlit)
            throw new NotSupportedException($"Vulkan cannot filter render target mipmaps for {tex.Desc.Format}.");
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }

        if (tex.PendingTransferQueueAcquire)
        {
            FlushPendingTransferQueueAcquireForTexture(tex);
        }
        MaterializePendingClear(tex);
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        RecordBlitMipChain(cmd, tex.Image, tex.Desc.Width, tex.Desc.Height, (int)tex.Depth, (uint)tex.Desc.MipLevels, tex.ArrayLayers,
            tex.CurrentLayout, tex.CurrentLayout);
        tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        ActiveProfiler?.RecordUpload(pixels.Length);
        var tex = _resources.GetTexture(texture);
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        if (tex.HasPendingColorClear)
        {
            tex.HasPendingColorClear = false;
            _texturesWithPendingClear.Remove(tex);
        }
        int w = Math.Max(1, tex.Desc.Width >> mipLevel);
        int h = Math.Max(1, tex.Desc.Height >> mipLevel);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        int tightRowBytes = checked(w * bpp);

        byte[]? rentedTight = null;
        byte[]? rentedPrepared = null;
        try
        {
            ReadOnlySpan<byte> tightSpan;
            if (rowPitch <= tightRowBytes || tex.Format.IsCompressed)
            {
                tightSpan = pixels;
            }
            else
            {
                int tightTotalBytes = checked(tightRowBytes * h);
                rentedTight = BigArrayPool<byte>.Shared.Rent(tightTotalBytes);
                PackTight2DInto(pixels, w, h, bpp, rowPitch, rentedTight.AsSpan(0, tightTotalBytes));
                tightSpan = rentedTight.AsSpan(0, tightTotalBytes);
            }

            bool regenerateMips = mipLevel == 0
                && tex.Desc.GenerateMips
                && tex.Desc.MipLevels > 1
                && tex.Desc.Dimension is ShaderPreviewTextureDimension.Texture2D
                    or ShaderPreviewTextureDimension.Cube
                    or ShaderPreviewTextureDimension.Texture2DArray
                    or ShaderPreviewTextureDimension.TextureCubeArray
                && (tex.Desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm);

            if (regenerateMips)
            {
                int mip0Bytes = checked(w * h * 4);
                ReadOnlySpan<byte> preparedSpan;
                if (tex.Format.UploadTransform == CpuUploadTransform.None)
                {
                    if (tightSpan.Length < mip0Bytes)
                    {
                        throw new ArgumentException($"Texture mip 0 upload requires at least {mip0Bytes} bytes.", nameof(pixels));
                    }
                    preparedSpan = tightSpan.Slice(0, mip0Bytes);
                }
                else
                {
                    int preparedLen = GetPreparedByteCount2D(tex.Format, tightSpan, w, h);
                    if (preparedLen < mip0Bytes)
                    {
                        throw new ArgumentException($"Texture mip 0 upload requires at least {mip0Bytes} bytes.", nameof(pixels));
                    }
                    rentedPrepared = BigArrayPool<byte>.Shared.Rent(preparedLen);
                    PrepareUploadBytes2DInto(tex.Desc.Format, tex.Format, tightSpan, w, h, rentedPrepared.AsSpan(0, preparedLen));
                    preparedSpan = rentedPrepared.AsSpan(0, mip0Bytes);
                }

                int mips = tex.Desc.MipLevels;
                ulong totalBytes = 0;
                for (int mip = 0; mip < mips; mip++)
                {
                    int mw = Math.Max(1, w >> mip);
                    int mh = Math.Max(1, h >> mip);
                    totalBytes = AlignUp(totalBytes, 16UL) + (ulong)checked(mw * mh * 4);
                }

                bool useMipPrePassTransfer = tex.LastUsedInBatchSeq == 0UL &&
                    !tex.PendingTransferQueueAcquire &&
                    !_batch.IsOpen &&
                    tex.ArrayLayers == 1 &&
                    (tex.Desc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) == 0 &&
                    _context.HasDedicatedTransferQueue &&
                    _context.UsesTimelineSync &&
                    _context.TransferQueueFamilyIndex != _context.QueueFamilyIndex;
                if (useMipPrePassTransfer)
                {
                    FlushPrePassStagingIfNeeded(totalBytes);
                }
                var mipStage = _uploads.Allocate(totalBytes, 16UL, preferBarDynamic: false);
                VkBufferImageCopy[]? rentedRegions = mips > 32 ? ArrayPool<VkBufferImageCopy>.Shared.Rent(mips) : null;
                Span<VkBufferImageCopy> regions = rentedRegions != null
                    ? rentedRegions.AsSpan(0, mips)
                    : stackalloc VkBufferImageCopy[mips];
                try
                {
                    int regionCount = 0;
                    UploadGeneratedRgba8MipChainToStaging(preparedSpan, w, h, mips, tex.Desc.Srgb, arraySlice,
                        mipStage, regions, ref regionCount);

                    uint mipFinalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                        ? VK_IMAGE_LAYOUT_GENERAL
                        : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

                    if (useMipPrePassTransfer)
                    {
                        nint xferMipCmd = BeginPrePassTransferCommandBuffer();
                        _context.TransitionImageLayout(xferMipCmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
                        fixed (VkBufferImageCopy* pRegions = regions)
                        {
                            _dev.CmdCopyBufferToImage(xferMipCmd, mipStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                                (uint)regionCount, pRegions);
                        }
                        _context.RecordTransferQueueReleaseImageBarrier(
                            xferMipCmd,
                            tex.Image,
                            tex.Format.AspectMask,
                            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                            mipFinalLayout,
                            (uint)mips,
                            tex.ArrayLayers);
                        _pendingPrePassStagingBytes += totalBytes;
                        tex.PendingTransferValue = _context.RecordingTransferValue;
                        tex.PendingTransferQueueFamily = _context.TransferQueueFamilyIndex;
                        tex.PendingAcquireOldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                        tex.CurrentLayout = mipFinalLayout;
                        _resources.PendingTransferAcquireTextures.Add(tex);
                        return;
                    }

                    if (tex.PendingTransferQueueAcquire)
                    {
                        FlushPendingTransferQueueAcquireForTexture(tex);
                    }
                    nint mipCmd = EnsureBatchRecording();
                    if (_inRenderPass) EndActiveRenderPass();
                    _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                        VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
                    fixed (VkBufferImageCopy* pRegions = regions)
                    {
                        _dev.CmdCopyBufferToImage(mipCmd, mipStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                            (uint)regionCount, pRegions);
                    }
                    _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        mipFinalLayout, (uint)mips, tex.ArrayLayers);
                    tex.CurrentLayout = mipFinalLayout;
                    tex.LastUsedInBatchSeq = _batch.Sequence;
                    return;
                }
                finally
                {
                    if (rentedRegions != null)
                    {
                        ArrayPool<VkBufferImageCopy>.Shared.Return(rentedRegions);
                    }
                }
            }

            int preparedByteCount = GetPreparedByteCount2D(tex.Format, tightSpan, w, h);
            bool useTexPrePassTransfer = tex.LastUsedInBatchSeq == 0UL &&
                !tex.PendingTransferQueueAcquire &&
                !_batch.IsOpen &&
                tex.ArrayLayers == 1 &&
                (tex.Desc.Usage & (PreviewTextureUsage.RenderTarget | PreviewTextureUsage.DepthStencil)) == 0 &&
                _context.HasDedicatedTransferQueue &&
                _context.UsesTimelineSync &&
                _context.TransferQueueFamilyIndex != _context.QueueFamilyIndex;
            if (useTexPrePassTransfer)
            {
                FlushPrePassStagingIfNeeded((ulong)preparedByteCount);
            }
            var texStage = _uploads.Allocate((ulong)preparedByteCount, 16UL, preferBarDynamic: false);
            PrepareUploadBytes2DInto(tex.Desc.Format, tex.Format, tightSpan, w, h,
                new Span<byte>(texStage.MappedPtr, preparedByteCount));
            var region = new VkBufferImageCopy
            {
                BufferOffset = texStage.Offset,
                BufferRowLength = 0,
                BufferImageHeight = 0,
                ImageSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = tex.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = (uint)mipLevel,
                    BaseArrayLayer = (uint)arraySlice,
                    LayerCount = 1
                },
                ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
            };

            uint finalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                ? VK_IMAGE_LAYOUT_GENERAL
                : tex.Format.IsDepth
                    ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                    : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            if (useTexPrePassTransfer)
            {
                nint xferCmd = BeginPrePassTransferCommandBuffer();
                _context.TransitionImageLayout(xferCmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
                _dev.CmdCopyBufferToImage(xferCmd, texStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
                _context.RecordTransferQueueReleaseImageBarrier(
                    xferCmd,
                    tex.Image,
                    tex.Format.AspectMask,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    finalLayout,
                    (uint)tex.Desc.MipLevels,
                    tex.ArrayLayers);
                _pendingPrePassStagingBytes += (ulong)preparedByteCount;
                tex.PendingTransferValue = _context.RecordingTransferValue;
                tex.PendingTransferQueueFamily = _context.TransferQueueFamilyIndex;
                tex.PendingAcquireOldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                tex.CurrentLayout = finalLayout;
                _resources.PendingTransferAcquireTextures.Add(tex);
                return;
            }

            if (tex.PendingTransferQueueAcquire)
            {
                FlushPendingTransferQueueAcquireForTexture(tex);
            }
            nint cmd = EnsureBatchRecording();
            if (_inRenderPass) EndActiveRenderPass();
            _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            _dev.CmdCopyBufferToImage(cmd, texStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
            _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                finalLayout, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            tex.CurrentLayout = finalLayout;
            tex.LastUsedInBatchSeq = _batch.Sequence;
        }
        finally
        {
            if (rentedPrepared != null)
            {
                BigArrayPool<byte>.Shared.Return(rentedPrepared);
            }
            if (rentedTight != null)
            {
                BigArrayPool<byte>.Shared.Return(rentedTight);
            }
        }
    }

    // Samplers

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        uint MapAddressMode(int wrapMode) => desc.BorderZero
            ? VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER
            : wrapMode switch
            {
                0 => VK_SAMPLER_ADDRESS_MODE_REPEAT,
                1 => VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                2 => VK_SAMPLER_ADDRESS_MODE_MIRRORED_REPEAT,
                3 => _caps.SupportsMirrorClampToEdge ? VK_SAMPLER_ADDRESS_MODE_MIRROR_CLAMP_TO_EDGE : VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                _ => throw new InvalidDataException($"Invalid sampler wrap mode {wrapMode}.")
            };

        uint addressModeU = MapAddressMode(desc.EffectiveWrapU);
        uint addressModeV = MapAddressMode(desc.EffectiveWrapV);
        uint addressModeW = MapAddressMode(desc.EffectiveWrapW);

        bool useAniso = desc.FilterMode > 0 && desc.Anisotropy > 1 && _caps.SupportsAnisotropy;
        (uint magFilter, uint minFilter, uint mipmapMode) = useAniso
            ? (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_LINEAR)
            : desc.FilterMode switch
            {
                0 => (VK_FILTER_NEAREST, VK_FILTER_NEAREST, VK_SAMPLER_MIPMAP_MODE_NEAREST),
                1 => (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_NEAREST),
                2 => (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_LINEAR),
                _ => throw new InvalidDataException($"Invalid sampler filter mode {desc.FilterMode}.")
            };

        var createInfo = new VkSamplerCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
            MagFilter = magFilter,
            MinFilter = minFilter,
            MipmapMode = mipmapMode,
            AddressModeU = addressModeU,
            AddressModeV = addressModeV,
            AddressModeW = addressModeW,
            MipLodBias = desc.MipBias,
            AnisotropyEnable = useAniso ? VK_TRUE : VK_FALSE,
            MaxAnisotropy = useAniso ? Math.Clamp(desc.Anisotropy, 1f, _caps.MaxAnisotropy) : 1f,
            CompareEnable = desc.Comparison ? VK_TRUE : VK_FALSE,
            CompareOp = desc.Comparison ? MapCompareOp(desc.ComparisonFunc) : VK_COMPARE_OP_ALWAYS,
            MinLod = 0f,
            MaxLod = VK_LOD_CLAMP_NONE,
            BorderColor = VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK
        };

        ulong sampler = 0;
        CheckResult(_dev.CreateSampler(_context.Device, &createInfo, null, &sampler), "vkCreateSampler");

        int id = _resources.NextHandleId++;
        _resources.Samplers.Add(id, new VkSamplerResource(sampler, desc));
        return new GpuSamplerHandle(id);
    }

    private void DetachTextureFromActiveState(GpuTextureHandle handle, VkTextureResource resource)
    {
        _compute.ForgetPendingAcquires(resource);
        if (resource.HasPendingColorClear || resource.HasPendingDepthClear)
        {
            resource.HasPendingColorClear = false;
            resource.HasPendingDepthClear = false;
            _texturesWithPendingClear.Remove(resource);
        }

        bool usedInActivePass = _activeRenderPass.DepthTarget == handle;
        if (!usedInActivePass)
        {
            Span<GpuTextureHandle> activeColors = stackalloc GpuTextureHandle[8];
            int colorCount = _activeRenderPass.CopyColorTargets(activeColors);
            for (int i = 0; i < colorCount; i++)
            {
                if (activeColors[i] == handle)
                {
                    usedInActivePass = true;
                    break;
                }
            }
        }
        if (usedInActivePass)
        {
            EndActiveRenderPass();
            _activeRenderPass = default;
        }
        else if (_inRenderPass && resource.LastUsedInBatchSeq == _batch.Sequence)
        {
            // If this texture is attached to the currently open render pass, close it before retiring its framebuffers.
            EndActiveRenderPass();
        }

        if (resource.PendingTransferQueueAcquire)
        {
            _context.SubmitTransferForRetirement(resource.PendingTransferValue);
            if (resource.ExportedImage != null)
                _context.WaitForRetiredTransfer(resource.PendingTransferValue);
            _resources.PendingTransferAcquireTextures.Remove(resource);
        }

        if (_textureBindingKeys.Remove(handle, out var texKeys))
        {
            foreach (var key in texKeys)
            {
                _boundTextures.Remove(key);
                _boundTextureMips.Remove(key);
                MarkSlotSetDirty(key.Slot, UnpackedFallbackTexture);
            }
        }
        if (_computeOutputTextureSlots.Remove(handle, out var outSlots))
        {
            foreach (int slot in outSlots)
            {
                _boundComputeOutputTextures.Remove(slot);
                _boundComputeOutputMips.Remove(slot);
                MarkSlotSetDirty(slot, UnpackedFallbackTexture);
            }
        }
        resource.ComputeStorageBindCount = 0;

        ulong retireSeq = resource.LastUsedInBatchSeq;
        _targets.InvalidateCachedFramebuffersForView(resource.AttachmentView, retireSeq);
        if (resource.SampledView != resource.AttachmentView)
        {
            _targets.InvalidateCachedFramebuffersForView(resource.SampledView, retireSeq);
        }
        if (resource.SubresourceAttachmentViews != null)
        {
            foreach (ulong subView in resource.SubresourceAttachmentViews.Values)
            {
                _targets.InvalidateCachedFramebuffersForView(subView, retireSeq);
            }
        }
        InvalidatePersistentBindlessView(resource.SampledView, retireSeq);
        _persistentDescriptors.InvalidateImageView(resource.SampledView, retireSeq);
        _globalBindlessHeap?.ReleaseTextureView(resource.SampledView, retireSeq);
        if (resource.AttachmentView != resource.SampledView)
        {
            InvalidatePersistentBindlessView(resource.AttachmentView, retireSeq);
            _persistentDescriptors.InvalidateImageView(resource.AttachmentView, retireSeq);
            _globalBindlessHeap?.ReleaseTextureView(resource.AttachmentView, retireSeq);
        }
        if (resource.SingleMipViews != null)
        {
            foreach (ulong mipView in resource.SingleMipViews.Values)
            {
                _targets.InvalidateCachedFramebuffersForView(mipView, retireSeq);
                InvalidatePersistentBindlessView(mipView, retireSeq);
                _persistentDescriptors.InvalidateImageView(mipView, retireSeq);
                _globalBindlessHeap?.ReleaseTextureView(mipView, retireSeq);
            }
        }
    }

    internal void DestroyExportedTextureDeferred(GpuTextureHandle handle, bool queuedFenceLessWait)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var resource))
        {
            return;
        }
        if (resource.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        DetachTextureFromActiveState(handle, resource);
        _resources.Textures.Remove(handle.Id);
        ulong externalWait = resource.ExportedImage?.ExternalWaitBatch ?? 0;
        if (queuedFenceLessWait || externalWait == _batch.Sequence)
        {
            // A fence-less semaphore wait was submitted after the last fenced batch; defer
            // destruction until the next fenced batch completes (or explicit Flush/Dispose).
            _deferredDestroyTextures.Add(new DeferredDestroyTexture(resource, Math.Max(resource.LastUsedInBatchSeq, externalWait)));
        }
        else
        {
            _retirement.Enqueue(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Texture,
                LastUsedBatchSeq = Math.Max(resource.LastUsedInBatchSeq, externalWait),
                Texture = resource
            });
        }
        MarkAllSetsDirty();
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var resource))
        {
            return;
        }
        if (resource.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        DetachTextureFromActiveState(handle, resource);
        _resources.Textures.Remove(handle.Id);
        ulong retireSeq = resource.LastUsedInBatchSeq;

        // A standalone semaphore wait has no fence of its own. If no subsequent batch
        // covers it, transfer ownership to the deferred queue instead of destroying early.
        if (resource.ExportedImage is { } export)
        {
            if (retireSeq == _batch.Sequence || export.ExternalWaitBatch == _batch.Sequence)
            {
                FlushPendingCommands();
            }
            if (export.ExternalWaitBatch == _batch.Sequence)
            {
                _deferredDestroyTextures.Add(new DeferredDestroyTexture(resource, Math.Max(retireSeq, export.ExternalWaitBatch)));
            }
            else
            {
                ulong waitSeq = Math.Max(retireSeq, export.ExternalWaitBatch);
                if (waitSeq > 0)
                {
                    _context.WaitForBatchSequence(waitSeq);
                }
                _retirement.DestroyTextureResource(resource);
            }
        }
        else
        {
            _retirement.Enqueue(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Texture,
                LastUsedBatchSeq = retireSeq,
                LastTransferValue = resource.PendingTransferValue,
                Texture = resource
            });
        }
        MarkAllSetsDirty();
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.Samplers.Remove(handle.Id, out var resource))
        {
            return;
        }
        if (resource.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }

        if (_samplerBindingKeys.Remove(handle, out var sampKeys))
        {
            foreach (var key in sampKeys)
            {
                _boundSamplers.Remove(key);
                MarkSlotSetDirty(key.Slot, UnpackedFallbackSampler);
            }
        }
        ulong retireSeq = _batch.IsOpen ? _batch.Sequence : (_batch.Sequence > 0 ? _batch.Sequence - 1 : 0);
        InvalidatePersistentBindlessSampler(resource.Sampler, retireSeq);
        _persistentDescriptors.InvalidateSampler(resource.Sampler, retireSeq);
        _globalBindlessHeap?.ReleaseSampler(resource.Sampler, retireSeq);
        if (resource.Sampler != 0)
        {
            _retirement.Enqueue(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Sampler,
                LastUsedBatchSeq = retireSeq,
                Handle = resource.Sampler
            });
        }
        MarkAllSetsDirty();
    }

    private ulong GetOrCreateSubresourceAttachmentView(VkTextureResource tex, int arraySlice, int mipSlice)
    {
        if (arraySlice < 0 && mipSlice == 0)
        {
            return tex.AttachmentView;
        }
        if (mipSlice < 0 || mipSlice >= tex.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipSlice), mipSlice,
                $"Mip slice {mipSlice} is outside the texture mip range [0, {tex.Desc.MipLevels - 1}].");
        }
        if (arraySlice >= (int)tex.ArrayLayers)
        {
            throw new ArgumentOutOfRangeException(nameof(arraySlice), arraySlice,
                $"Array slice {arraySlice} is outside the texture array range [0, {tex.ArrayLayers - 1}].");
        }

        var key = (arraySlice, mipSlice);
        if (tex.SubresourceAttachmentViews != null && tex.SubresourceAttachmentViews.TryGetValue(key, out ulong cached))
        {
            return cached;
        }

        var identity = new VkComponentMapping
        {
            R = VK_COMPONENT_SWIZZLE_IDENTITY,
            G = VK_COMPONENT_SWIZZLE_IDENTITY,
            B = VK_COMPONENT_SWIZZLE_IDENTITY,
            A = VK_COMPONENT_SWIZZLE_IDENTITY
        };
        uint baseLayer = arraySlice >= 0 ? (uint)arraySlice : 0u;
        uint layerCount = arraySlice >= 0 ? 1u : tex.ArrayLayers;
        uint viewType = layerCount > 1 ? VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK_IMAGE_VIEW_TYPE_2D;
        ulong view = CreateImageViewInternal(tex.Image, viewType, tex.Format.VkFormat, identity, tex.Format.AspectMask,
            (uint)mipSlice, 1u, baseLayer, layerCount);
        tex.SubresourceAttachmentViews ??= new Dictionary<(int ArraySlice, int MipSlice), ulong>();
        tex.SubresourceAttachmentViews[key] = view;
        return view;
    }
}
