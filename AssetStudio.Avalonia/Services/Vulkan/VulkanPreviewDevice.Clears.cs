using System;
using System.Collections.Generic;
using System.Linq;
using NumericsVector4 = System.Numerics.Vector4;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    private readonly List<VkTextureResource> _texturesWithPendingClear = new();

    private void MaterializeAllPendingClears()
    {
        if (_texturesWithPendingClear.Count == 0)
        {
            return;
        }
        for (int i = _texturesWithPendingClear.Count - 1; i >= 0; i--)
        {
            MaterializePendingClear(_texturesWithPendingClear[i]);
        }
        _texturesWithPendingClear.Clear();
    }

    private void MaterializePendingClear(VkTextureResource tex)
    {
        if (!tex.HasPendingColorClear && !tex.HasPendingDepthClear)
        {
            return;
        }

        if (tex.HasPendingColorClear)
        {
            NumericsVector4 color = tex.PendingColorClearValue;
            tex.HasPendingColorClear = false;
            _texturesWithPendingClear.Remove(tex);
            if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
            {
                ClearMsaaColorTarget(tex, color);
            }
            else
            {
                ExecuteImmediateColorClear(tex, color, arraySlice: -1, mipLevel: 0, clearAllMips: true);
            }
        }

        if (tex.HasPendingDepthClear)
        {
            float depthVal = tex.PendingDepthClearValue;
            bool clearStencil = tex.PendingDepthClearStencil;
            tex.HasPendingDepthClear = false;
            _texturesWithPendingClear.Remove(tex);
            if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
            {
                ClearMsaaDepthTarget(tex, depthVal, clearStencil);
            }
            else
            {
                ExecuteImmediateDepthClear(tex, depthVal, clearStencil);
            }
        }
    }

    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f)
    {
        if (colorTarget.IsValid)
        {
            ClearColor(colorTarget, new NumericsVector4(background, background, background, 1f));
        }
        if (depthTarget.IsValid)
        {
            ClearDepth(depthTarget, depthValue, clearStencil: true);
        }
        if (showBackgroundPattern && colorTarget.IsValid)
        {
            ClearBackgroundTiles(colorTarget, size);
        }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
        ClearColorInternal(colorTarget, color, arraySlice: -1, mipLevel: 0, clearAllMips: true);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
        ClearColorInternal(colorTarget, color, arraySlice, mipLevel, clearAllMips: false);

    private void ClearColorInternal(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel, bool clearAllMips)
    {
        var tex = _resources.GetTexture(colorTarget);
        // Defer full-surface color clears for single-mip render targets into VK_ATTACHMENT_LOAD_OP_CLEAR on the next render pass.
        if (clearAllMips && arraySlice < 0 && tex.Desc.MipLevels == 1 && (tex.Usage & VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT) != 0)
        {
            if (_inRenderPass)
            {
                EndActiveRenderPass();
            }
            if (!tex.HasPendingColorClear && !tex.HasPendingDepthClear)
            {
                _texturesWithPendingClear.Add(tex);
            }
            tex.HasPendingColorClear = true;
            tex.PendingColorClearValue = color;
            return;
        }

        if (tex.HasPendingColorClear)
        {
            MaterializePendingClear(tex);
        }

        if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
        {
            // Vulkan spec forbids vkCmdClearColorImage on multisampled images; clear via render pass attachment.
            ClearMsaaColorTarget(tex, color);
            return;
        }

        ExecuteImmediateColorClear(tex, color, arraySlice, mipLevel, clearAllMips);
    }

    private bool AnyPendingClearUsedByCompute()
    {
        ulong pendingCompute = _compute.PendingBufferSequence;
        if (pendingCompute == 0 || _texturesWithPendingClear.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < _texturesWithPendingClear.Count; i++)
        {
            if (_texturesWithPendingClear[i].IsUsedByCompute(pendingCompute))
            {
                return true;
            }
        }
        return false;
    }

    private void ExecuteImmediateColorClear(VkTextureResource tex, NumericsVector4 color, int arraySlice, int mipLevel, bool clearAllMips)
    {
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        var clearVal = new VkClearColorValue
        {
            Float0 = color.X,
            Float1 = color.Y,
            Float2 = color.Z,
            Float3 = color.W
        };
        var range = new VkImageSubresourceRange
        {
            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
            BaseMipLevel = clearAllMips ? 0u : checked((uint)mipLevel),
            LevelCount = clearAllMips ? (uint)tex.Desc.MipLevels : 1u,
            BaseArrayLayer = arraySlice >= 0 ? checked((uint)arraySlice) : 0u,
            LayerCount = arraySlice >= 0 ? 1u : tex.ArrayLayers
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        if (tex.CurrentLayout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL)
        {
            _context.EmitMemoryBarrier2(
                cmd,
                VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT,
                VK_PIPELINE_STAGE_2_CLEAR_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT);
        }
        else
        {
            _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        }
        _dev.CmdClearColorImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clearVal, 1, &range);
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    private void ClearMsaaColorTarget(VkTextureResource tex, NumericsVector4 color)
    {
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        var clearVal = new VkClearValue
        {
            Color = new VkClearColorValue { Float0 = color.X, Float1 = color.Y, Float2 = color.Z, Float3 = color.W }
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers, synchronizeAccess: _pipelines.UsesDynamicRendering);
        if (_pipelines.UsesDynamicRendering)
        {
            var colorAtt = new VkRenderingAttachmentInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                ImageView = tex.AttachmentView,
                ImageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                ResolveMode = VK_RESOLVE_MODE_NONE,
                LoadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                ClearValue = clearVal
            };
            var renderingInfo = new VkRenderingInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
                LayerCount = Math.Max(1u, tex.ArrayLayers),
                ColorAttachmentCount = 1u,
                PColorAttachments = &colorAtt
            };
            _dev.CmdBeginRendering(cmd, &renderingInfo);
            _renderPassesBegun++;
            _dev.CmdEndRendering(cmd);
        }
        else
        {
            Span<uint> fmts = [tex.Format.VkFormat];
            ulong rp = _targets.GetOrCreateRenderPass(RenderPassKey.Create(
                fmts,
                VK_FORMAT_UNDEFINED,
                tex.SampleCountBits,
                clearColorOnLoad: true,
                clearDepthOnLoad: false));

            Span<ulong> views = [tex.AttachmentView];
            ulong fb = _targets.GetOrCreateFramebuffer(rp, views, (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = rp,
                Framebuffer = fb,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
                ClearValueCount = 1,
                PClearValues = &clearVal
            };
            _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
            _renderPassesBegun++;
            _dev.CmdEndRenderPass(cmd);
        }
        tex.CurrentLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var tex = _resources.GetTexture(depthTarget);
        // Defer full-surface depth clears for single-mip depth targets into VK_ATTACHMENT_LOAD_OP_CLEAR on the next render pass.
        if (tex.Desc.MipLevels == 1 && (tex.Usage & VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT) != 0)
        {
            if (_inRenderPass)
            {
                EndActiveRenderPass();
            }
            if (!tex.HasPendingColorClear && !tex.HasPendingDepthClear)
            {
                _texturesWithPendingClear.Add(tex);
            }
            bool preserveStencil = tex.HasPendingDepthClear && tex.PendingDepthClearStencil;
            tex.HasPendingDepthClear = true;
            tex.PendingDepthClearValue = value;
            tex.PendingDepthClearStencil = (preserveStencil || clearStencil) && tex.Format.HasStencil;
            return;
        }

        if (tex.HasPendingDepthClear)
        {
            MaterializePendingClear(tex);
        }

        if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
        {
            ClearMsaaDepthTarget(tex, value, clearStencil);
            return;
        }

        ExecuteImmediateDepthClear(tex, value, clearStencil);
    }

    private void ExecuteImmediateDepthClear(VkTextureResource tex, float value, bool clearStencil)
    {
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        uint aspect = (clearStencil && tex.Format.HasStencil) ? tex.Format.AspectMask : VK_IMAGE_ASPECT_DEPTH_BIT;
        var clearVal = new VkClearDepthStencilValue { Depth = value, Stencil = 0 };
        var range = new VkImageSubresourceRange
        {
            AspectMask = aspect,
            BaseMipLevel = 0,
            LevelCount = (uint)tex.Desc.MipLevels,
            BaseArrayLayer = 0,
            LayerCount = tex.ArrayLayers
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        if (tex.CurrentLayout == VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL)
        {
            _context.EmitMemoryBarrier2(
                cmd,
                VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT,
                VK_PIPELINE_STAGE_2_CLEAR_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT);
        }
        else
        {
            _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
        }
        _dev.CmdClearDepthStencilImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clearVal, 1, &range);
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    private void ClearMsaaDepthTarget(VkTextureResource tex, float value, bool clearStencil)
    {
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        var clearVal = new VkClearValue
        {
            DepthStencil = new VkClearDepthStencilValue { Depth = value, Stencil = 0 }
        };

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers, synchronizeAccess: _pipelines.UsesDynamicRendering);
        if (_pipelines.UsesDynamicRendering)
        {
            var depthAtt = new VkRenderingAttachmentInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                ImageView = tex.AttachmentView,
                ImageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                ResolveMode = VK_RESOLVE_MODE_NONE,
                LoadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                ClearValue = clearVal
            };
            var stencilAtt = new VkRenderingAttachmentInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                ImageView = tex.AttachmentView,
                ImageLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                ResolveMode = VK_RESOLVE_MODE_NONE,
                LoadOp = clearStencil ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                ClearValue = clearVal
            };
            var renderingInfo = new VkRenderingInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
                LayerCount = Math.Max(1u, tex.ArrayLayers),
                PDepthAttachment = &depthAtt,
                PStencilAttachment = tex.Format.HasStencil ? &stencilAtt : null
            };
            _dev.CmdBeginRendering(cmd, &renderingInfo);
            _renderPassesBegun++;
            _dev.CmdEndRendering(cmd);
        }
        else
        {
            ulong rp = _targets.GetOrCreateRenderPass(RenderPassKey.Create(
                [],
                tex.Format.VkFormat,
                tex.SampleCountBits,
                clearColorOnLoad: false,
                clearDepthOnLoad: true,
                clearStencilOnLoad: clearStencil && tex.Format.HasStencil));

            Span<ulong> views = [tex.AttachmentView];
            ulong fb = _targets.GetOrCreateFramebuffer(rp, views, (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = rp,
                Framebuffer = fb,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
                ClearValueCount = 1,
                PClearValues = &clearVal
            };
            _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
            _renderPassesBegun++;
            _dev.CmdEndRenderPass(cmd);
        }
        tex.CurrentLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    private void ClearBackgroundTiles(GpuTextureHandle colorTarget, int size)
    {
        var tex = _resources.GetTexture(colorTarget);
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        MaterializePendingClear(tex);
        const int tiles = 8;
        int clampedWidth = Math.Min(size, tex.Desc.Width);
        int clampedHeight = Math.Min(size, tex.Desc.Height);
        if (clampedWidth <= 0 || clampedHeight <= 0)
        {
            return;
        }

        var clearAtt = new VkClearAttachment
        {
            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
            ColorAttachment = 0,
            ClearValue = new VkClearValue
            {
                Color = new VkClearColorValue { Float0 = 0.32f, Float1 = 0.35f, Float2 = 0.40f, Float3 = 1f }
            }
        };

        VkClearRect* rects = stackalloc VkClearRect[32];
        int rectCount = 0;
        for (int row = 0; row < tiles; row++)
        {
            int top = Math.Min(clampedHeight, row * size / tiles);
            int bottom = Math.Min(clampedHeight, (row + 1) * size / tiles);
            if (bottom <= top) continue;

            for (int col = row % 2; col < tiles; col += 2)
            {
                int left = Math.Min(clampedWidth, col * size / tiles);
                int right = Math.Min(clampedWidth, (col + 1) * size / tiles);
                if (right <= left) continue;

                rects[rectCount++] = new VkClearRect
                {
                    Rect = new VkRect2D
                    {
                        Offset = new VkOffset2D { X = left, Y = top },
                        Extent = new VkExtent2D { Width = (uint)(right - left), Height = (uint)(bottom - top) }
                    },
                    BaseArrayLayer = 0,
                    LayerCount = tex.ArrayLayers
                };
            }
        }

        if (rectCount == 0)
        {
            return;
        }

        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers, synchronizeAccess: _pipelines.UsesDynamicRendering);
        if (_pipelines.UsesDynamicRendering)
        {
            var colorAtt = new VkRenderingAttachmentInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO,
                ImageView = tex.AttachmentView,
                ImageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                ResolveMode = VK_RESOLVE_MODE_NONE,
                LoadOp = VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE
            };
            var renderingInfo = new VkRenderingInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDERING_INFO,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
                LayerCount = Math.Max(1u, tex.ArrayLayers),
                ColorAttachmentCount = 1u,
                PColorAttachments = &colorAtt
            };
            _dev.CmdBeginRendering(cmd, &renderingInfo);
            _renderPassesBegun++;
            _dev.CmdClearAttachments(cmd, 1, &clearAtt, (uint)rectCount, rects);
            _dev.CmdEndRendering(cmd);
        }
        else
        {
            Span<uint> fmts = [tex.Format.VkFormat];
            ulong rp = _targets.GetOrCreateRenderPass(RenderPassKey.Create(
                fmts,
                VK_FORMAT_UNDEFINED,
                tex.SampleCountBits,
                clearColorOnLoad: false,
                clearDepthOnLoad: false));

            Span<ulong> views = [tex.AttachmentView];
            ulong fb = _targets.GetOrCreateFramebuffer(rp, views, (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = rp,
                Framebuffer = fb,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } }
            };
            _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
            _renderPassesBegun++;
            _dev.CmdClearAttachments(cmd, 1, &clearAtt, (uint)rectCount, rects);
            _dev.CmdEndRenderPass(cmd);
        }
        tex.CurrentLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        tex.LastUsedInBatchSeq = _batch.Sequence;
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        var res = _resources.GetComputeBuffer(buffer);
        if (res.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();
        const ulong consumerStages =
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT |
            VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT |
            VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT |
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT |
            VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT;
        if (res.LastUsedInBatchSeq == _batch.Sequence || _context.IsBatchSeqInFlight(res.LastUsedInBatchSeq))
        {
            _context.EmitBufferBarrier2(
                cmd,
                res.Buffer,
                0UL,
                VK_WHOLE_SIZE,
                consumerStages,
                VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT |
                    VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_2_TRANSFER_READ_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT,
                VK_PIPELINE_STAGE_2_CLEAR_BIT,
                VK_ACCESS_2_TRANSFER_WRITE_BIT);
        }
        _dev.CmdFillBuffer(cmd, res.Buffer, 0, VK_WHOLE_SIZE, 0u);
        _context.EmitBufferBarrier2(
            cmd,
            res.Buffer,
            0UL,
            VK_WHOLE_SIZE,
            VK_PIPELINE_STAGE_2_CLEAR_BIT,
            VK_ACCESS_2_TRANSFER_WRITE_BIT,
            consumerStages,
            VK_ACCESS_2_SHADER_STORAGE_READ_BIT | VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT |
                VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT | VK_ACCESS_2_TRANSFER_READ_BIT);
        res.LastUsedInBatchSeq = _batch.Sequence;
    }

    public void ClearComputeOutput(GpuTextureHandle texture)
    {
        ClearColor(texture, NumericsVector4.Zero);
    }
}
