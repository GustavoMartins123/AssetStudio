using System;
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
        ResolvedVkFormat fmt = _formats.ResolveTextureFormat(effectiveFormat, desc.Srgb);
        bool generateMips = desc.GenerateMips
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && desc.SampleCount <= 1
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1)
            && !fmt.IsCompressed
            && !fmt.IsDepth
            && (effectiveFormat is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm
                || (effectiveFormat == PreviewTextureFormat.Rgba16Float && initialData.IsEmpty &&
                    (desc.Usage & PreviewTextureUsage.RenderTarget) != 0));
        int effectiveMipLevels = generateMips
            ? PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height)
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
            memoryAlloc = new VulkanMemoryAllocation(exportedImage.Memory, 0UL, exportedImage.AllocationSize, 0u, null, null, isDedicated: true);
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

            VkComponentMapping swizzle = desc.Format == PreviewTextureFormat.A8Unorm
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
            if (desc.Format == PreviewTextureFormat.A8Unorm || attachAspect != sampledAspect || effectiveMipLevels > 1)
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
                    ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                    _ => VK_IMAGE_VIEW_TYPE_2D
                };
                uint attachLayers = desc.Dimension is ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray ? arrayLayers : 1u;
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
                if (memoryAlloc.Memory != 0) _dev.FreeMemory(_context.Device, memoryAlloc.Memory, null);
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

        var uploadPayloads = new List<(byte[]? Bytes, VkBufferImageCopy Region)>();
        ulong totalStagingBytes = 0;

        if (desc.Dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                int d = Math.Max(1, desc.Depth >> mip);
                ReadOnlySpan<byte> mipSlice = GetSubresourceSlice(initialData, subresources, mip);
                if (mipSlice.IsEmpty) continue;

                byte[] prepared = PrepareUploadBytes3D(desc.Format, fmt, mipSlice, w, h, d);
                ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                var region = new VkBufferImageCopy
                {
                    BufferOffset = alignedOffset,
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
                uploadPayloads.Add((prepared, region));
                totalStagingBytes = alignedOffset + (ulong)prepared.Length;
            }
        }
        else if (desc.GenerateMips && desc.Dimension == ShaderPreviewTextureDimension.Texture2D && mips > 1 &&
            (subresources.IsEmpty || subresources.Length == 1) &&
            (desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm))
        {
            ReadOnlySpan<byte> mip0Slice = GetSubresourceSlice(initialData, subresources, 0);
            if (!mip0Slice.IsEmpty)
            {
                int tightRowBytes = checked(desc.Width * 4);
                int srcRowPitch = !subresources.IsEmpty && subresources[0].RowPitch > tightRowBytes
                    ? subresources[0].RowPitch
                    : tightRowBytes;
                byte[] mip0Tight = PackTight2D(mip0Slice, desc.Width, desc.Height, 4, srcRowPitch);
                byte[][] generatedChain = GenerateRgba8MipChain(mip0Tight, desc.Width, desc.Height, mips, desc.Srgb);
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    byte[] levelBytes = generatedChain[mip];
                    ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                    var region = new VkBufferImageCopy
                    {
                        BufferOffset = alignedOffset,
                        BufferRowLength = 0,
                        BufferImageHeight = 0,
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                            MipLevel = (uint)mip,
                            BaseArrayLayer = 0,
                            LayerCount = 1
                        },
                        ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
                    };
                    uploadPayloads.Add((levelBytes, region));
                    totalStagingBytes = alignedOffset + (ulong)levelBytes.Length;
                }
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

                    byte[]? prepared = fmt.UploadTransform == CpuUploadTransform.None
                        ? null : PrepareUploadBytes2D(desc.Format, fmt, slice, w, h);
                    ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                    var region = new VkBufferImageCopy
                    {
                        BufferOffset = alignedOffset,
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
                    uploadPayloads.Add((prepared, region));
                    totalStagingBytes = alignedOffset + (ulong)(prepared?.Length ?? slice.Length);
                }
            }
        }

        if (uploadPayloads.Count == 0 || totalStagingBytes == 0)
        {
            return;
        }

        var stage = _uploads.Allocate(totalStagingBytes, 16UL);
        var regions = new VkBufferImageCopy[uploadPayloads.Count];
        for (int i = 0; i < uploadPayloads.Count; i++)
        {
            var (bytes, region) = uploadPayloads[i];
            ReadOnlySpan<byte> source = bytes != null ? bytes : GetSubresourceSlice(initialData, subresources,
                checked((int)(region.ImageSubresource.BaseArrayLayer * mips + region.ImageSubresource.MipLevel)));
            source.CopyTo(new Span<byte>((byte*)stage.MappedPtr + region.BufferOffset, source.Length));
            region.BufferOffset += stage.Offset;
            regions[i] = region;
        }

        uint finalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
            ? VK_IMAGE_LAYOUT_GENERAL
            : fmt.IsDepth
                ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
        fixed (VkBufferImageCopy* pRegions = regions)
        {
            _dev.CmdCopyBufferToImage(cmd, stage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                (uint)regions.Length, pRegions);
        }
        _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            finalLayout, (uint)mips, tex.ArrayLayers);
        tex.CurrentLayout = finalLayout;
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    public void GenerateTextureMips(GpuTextureHandle texture)
    {
        var tex = _resources.GetTexture(texture);
        if (!tex.Desc.GenerateMips || tex.Desc.MipLevels <= 1 || tex.ArrayLayers != 1 ||
            (tex.Desc.Usage & PreviewTextureUsage.RenderTarget) == 0)
            throw new InvalidOperationException("The Vulkan render target has no mip chain.");

        MaterializePendingClear(tex);
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        const uint aspect = VK_IMAGE_ASPECT_COLOR_BIT;
        uint count = (uint)tex.Desc.MipLevels;
        _context.TransitionImageLayout(cmd, tex.Image, aspect, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, 1);
        _context.TransitionImageLayout(cmd, tex.Image, aspect, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, count - 1, 1, baseMipLevel: 1);
        int width = tex.Desc.Width, height = tex.Desc.Height;
        for (uint level = 1; level < count; level++)
        {
            int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2);
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = level - 1, LayerCount = 1 },
                SrcOffsets1 = new VkOffset3D { X = width, Y = height, Z = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = aspect, MipLevel = level, LayerCount = 1 },
                DstOffsets1 = new VkOffset3D { X = w, Y = h, Z = 1 }
            };
            _dev.CmdBlitImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_LINEAR);
            _context.TransitionImageLayout(cmd, tex.Image, aspect, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, 1, baseMipLevel: level);
            width = w;
            height = h;
        }
        tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        ActiveProfiler?.RecordUpload(pixels.Length);
        WaitForCompute();
        var tex = _resources.GetTexture(texture);
        if (tex.HasPendingColorClear)
        {
            tex.HasPendingColorClear = false;
            _texturesWithPendingClear.Remove(tex);
        }
        int w = Math.Max(1, tex.Desc.Width >> mipLevel);
        int h = Math.Max(1, tex.Desc.Height >> mipLevel);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        int tightRowBytes = checked(w * bpp);

        byte[] tight;
        if (rowPitch <= tightRowBytes || tex.Format.IsCompressed)
        {
            tight = pixels.ToArray();
        }
        else
        {
            tight = new byte[checked(tightRowBytes * h)];
            for (int y = 0; y < h; y++)
            {
                pixels.Slice(y * rowPitch, tightRowBytes).CopyTo(tight.AsSpan(y * tightRowBytes, tightRowBytes));
            }
        }

        byte[] prepared = PrepareUploadBytes2D(tex.Desc.Format, tex.Format, tight, w, h);

        bool regenerateMips = mipLevel == 0
            && tex.Desc.GenerateMips
            && tex.Desc.MipLevels > 1
            && tex.Desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && (tex.Desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm);

        if (regenerateMips)
        {
            int mips = tex.Desc.MipLevels;
            byte[][] mipChain = GenerateRgba8MipChain(prepared, w, h, mips, tex.Desc.Srgb);
            var regions = new VkBufferImageCopy[mips];
            ulong totalBytes = 0;
            for (int mip = 0; mip < mips; mip++)
            {
                int mw = Math.Max(1, w >> mip);
                int mh = Math.Max(1, h >> mip);
                ulong offset = AlignUp(totalBytes, 16UL);
                regions[mip] = new VkBufferImageCopy
                {
                    BufferOffset = offset,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = (uint)mip,
                        BaseArrayLayer = (uint)arraySlice,
                        LayerCount = 1
                    },
                    ImageExtent = new VkExtent3D { Width = (uint)mw, Height = (uint)mh, Depth = 1 }
                };
                totalBytes = offset + (ulong)mipChain[mip].Length;
            }

            var mipStage = _uploads.Allocate(totalBytes, 16UL);
            for (int mip = 0; mip < mips; mip++)
            {
                mipChain[mip].CopyTo(new Span<byte>((byte*)mipStage.MappedPtr + regions[mip].BufferOffset, mipChain[mip].Length));
                regions[mip].BufferOffset += mipStage.Offset;
            }

            uint mipFinalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                ? VK_IMAGE_LAYOUT_GENERAL
                : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            nint mipCmd = EnsureBatchRecording();
            EndActiveRenderPass();
            _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
            fixed (VkBufferImageCopy* pRegions = regions)
            {
                _dev.CmdCopyBufferToImage(mipCmd, mipStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    (uint)mips, pRegions);
            }
            _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                mipFinalLayout, (uint)mips, tex.ArrayLayers);
            tex.CurrentLayout = mipFinalLayout;
            tex.LastUsedInBatchSeq = _batch.Sequence;
            return;
        }

        var texStage = _uploads.Allocate((ulong)prepared.Length, 16UL);
        prepared.AsSpan().CopyTo(new Span<byte>(texStage.MappedPtr, prepared.Length));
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

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        _dev.CmdCopyBufferToImage(cmd, texStage.Buffer, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
        _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
            finalLayout, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        tex.CurrentLayout = finalLayout;
        tex.LastUsedInBatchSeq = _batch.Sequence;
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

        foreach (var (key, value) in _boundTextures)
        {
            if (value == handle)
            {
                _boundTextures.Remove(key);
                _boundTextureMips.Remove(key);
            }
        }
        foreach (var (slot, value) in _boundComputeOutputTextures)
        {
            if (value == handle)
            {
                _boundComputeOutputTextures.Remove(slot);
                _boundComputeOutputMips.Remove(slot);
            }
        }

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
        InvalidatePersistentBindlessView(resource.SampledView);
        if (resource.AttachmentView != resource.SampledView)
        {
            InvalidatePersistentBindlessView(resource.AttachmentView);
        }
    }

    internal void DestroyExportedTextureDeferred(GpuTextureHandle handle, bool queuedFenceLessWait)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_resources.Textures.Remove(handle.Id, out var resource))
        {
            return;
        }

        DetachTextureFromActiveState(handle, resource);
        ulong externalWait = resource.ExportedImage?.ExternalWaitBatch ?? 0;
        if (queuedFenceLessWait || externalWait == _batch.Sequence)
        {
            // A fence-less semaphore wait was submitted after the last fenced batch; defer
            // destruction until the next fenced batch completes (or explicit Flush/Dispose).
            _deferredDestroyTextures.Add(resource);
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
        _bindingGeneration++;
        _bindlessBindingGeneration++;
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_resources.Textures.Remove(handle.Id, out var resource))
        {
            return;
        }

        DetachTextureFromActiveState(handle, resource);
        ulong retireSeq = resource.LastUsedInBatchSeq;

        // A standalone semaphore wait has no fence of its own. If no subsequent batch
        // covers it, transfer ownership to the deferred queue instead of destroying early.
        if (resource.ExportedImage is { } export)
        {
            FlushPendingCommands();
            if (export.ExternalWaitBatch == _batch.Sequence)
                _deferredDestroyTextures.Add(resource);
            else
            {
                _context.WaitAllInFlightSubmits();
                _retirement.DestroyTextureResource(resource);
            }
        }
        else
        {
            _retirement.Enqueue(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Texture,
                LastUsedBatchSeq = retireSeq,
                Texture = resource
            });
        }
        _bindingGeneration++;
        _bindlessBindingGeneration++;
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_resources.Samplers.Remove(handle.Id, out var resource))
        {
            return;
        }

        foreach (var (key, value) in _boundSamplers)
        {
            if (value == handle) _boundSamplers.Remove(key);
        }
        foreach (var gp in _resources.GraphicsPipelines.Values)
        {
            foreach (var pbs in gp.PersistentBindlessSets) pbs?.InvalidateSampler(resource.Sampler);
        }
        foreach (var cp in _resources.ComputePipelines.Values)
        {
            foreach (var pbs in cp.PersistentBindlessSets) pbs?.InvalidateSampler(resource.Sampler);
        }
        if (resource.Sampler != 0)
        {
            _retirement.Enqueue(new DeferredDestroyEntry
            {
                Kind = DeferredDestroyKind.Sampler,
                LastUsedBatchSeq = _batch.IsOpen ? _batch.Sequence : (_batch.Sequence > 0 ? _batch.Sequence - 1 : 0),
                Handle = resource.Sampler
            });
        }
        _bindingGeneration++;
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
