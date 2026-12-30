using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct RenderPassKey(
    uint Color0, uint Color1, uint Color2, uint Color3,
    uint Color4, uint Color5, uint Color6, uint Color7,
    int ColorCount,
    uint DepthFormat,
    uint SampleBits,
    bool ClearColorOnLoad,
    bool ClearDepthOnLoad,
    bool ClearStencilOnLoad = false)
{
    public static RenderPassKey Create(
        ReadOnlySpan<uint> colorFormats,
        uint depthFormat,
        uint sampleBits,
        bool clearColorOnLoad,
        bool clearDepthOnLoad,
        bool clearStencilOnLoad = false) => new(
        colorFormats.Length > 0 ? colorFormats[0] : 0u,
        colorFormats.Length > 1 ? colorFormats[1] : 0u,
        colorFormats.Length > 2 ? colorFormats[2] : 0u,
        colorFormats.Length > 3 ? colorFormats[3] : 0u,
        colorFormats.Length > 4 ? colorFormats[4] : 0u,
        colorFormats.Length > 5 ? colorFormats[5] : 0u,
        colorFormats.Length > 6 ? colorFormats[6] : 0u,
        colorFormats.Length > 7 ? colorFormats[7] : 0u,
        colorFormats.Length,
        depthFormat,
        sampleBits,
        clearColorOnLoad,
        clearDepthOnLoad,
        clearStencilOnLoad);

    public uint GetColorFormat(int index) => index switch
    {
        0 => Color0, 1 => Color1, 2 => Color2, 3 => Color3,
        4 => Color4, 5 => Color5, 6 => Color6, 7 => Color7,
        _ => 0u
    };
}

internal readonly record struct FramebufferKey(
    ulong RenderPass,
    ulong Att0, ulong Att1, ulong Att2, ulong Att3,
    ulong Att4, ulong Att5, ulong Att6, ulong Att7, ulong Att8,
    int AttachmentCount,
    uint Width,
    uint Height,
    uint Layers)
{
    public static FramebufferKey Create(ulong renderPass, ReadOnlySpan<ulong> attachments, uint width, uint height, uint layers) => new(
        renderPass,
        attachments.Length > 0 ? attachments[0] : 0UL,
        attachments.Length > 1 ? attachments[1] : 0UL,
        attachments.Length > 2 ? attachments[2] : 0UL,
        attachments.Length > 3 ? attachments[3] : 0UL,
        attachments.Length > 4 ? attachments[4] : 0UL,
        attachments.Length > 5 ? attachments[5] : 0UL,
        attachments.Length > 6 ? attachments[6] : 0UL,
        attachments.Length > 7 ? attachments[7] : 0UL,
        attachments.Length > 8 ? attachments[8] : 0UL,
        attachments.Length,
        width,
        height,
        layers);

    public bool ReferencesView(ulong view) =>
        (AttachmentCount > 0 && Att0 == view) || (AttachmentCount > 1 && Att1 == view) ||
        (AttachmentCount > 2 && Att2 == view) || (AttachmentCount > 3 && Att3 == view) ||
        (AttachmentCount > 4 && Att4 == view) || (AttachmentCount > 5 && Att5 == view) ||
        (AttachmentCount > 6 && Att6 == view) || (AttachmentCount > 7 && Att7 == view) ||
        (AttachmentCount > 8 && Att8 == view);
}

internal readonly record struct TempTexturePoolKey(
    int Width,
    int Height,
    PreviewTextureFormat Format,
    PreviewTextureUsage Usage,
    int SampleCount,
    bool IncludeStencil = false);

/// <summary>Owns render passes, reusable temporary textures and framebuffer references to borrowed attachment views.</summary>
internal sealed unsafe class VulkanRenderTargetCache(VulkanContext context, VulkanResourceRetirement retirement)
{
    private const int IdleTempPoolTrimGenerations = 3;

    private sealed class PooledTempTexture(VkTextureResource texture, long lastTrimGeneration)
    {
        public VkTextureResource Texture { get; } = texture;
        public long LastTrimGeneration { get; set; } = lastTrimGeneration;
    }

    internal long FramebuffersCreated { get; set; }
    private readonly List<FramebufferKey> _invalidated = new();
    private readonly Dictionary<RenderPassKey, ulong> _renderPasses = new();
    private readonly Dictionary<FramebufferKey, ulong> _framebufferCache = new();
    private readonly Dictionary<TempTexturePoolKey, List<PooledTempTexture>> _tempTexturePool = new();
    private long _tempPoolBytes;
    private int _tempPoolCount;
    private long _trimGeneration;

    internal long TempPoolBytes => Math.Max(0L, _tempPoolBytes);
    internal int TempPoolCount => _tempPoolCount;

    internal bool TryRentTempTexture(in TempTexturePoolKey key, Func<ulong, bool> isBatchInUse, out VkTextureResource texture)
    {
        if (_tempTexturePool.TryGetValue(key, out var list))
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var entry = list[i];
                if (isBatchInUse(entry.Texture.LastUsedInBatchSeq))
                {
                    continue;
                }
                list.RemoveAt(i);
                long estBytes = EstimatePooledTextureBytes(entry.Texture);
                _tempPoolBytes = _tempPoolBytes > estBytes ? _tempPoolBytes - estBytes : 0L;
                if (_tempPoolCount > 0)
                {
                    _tempPoolCount--;
                }
                texture = entry.Texture;
                return true;
            }
        }
        texture = null!;
        return false;
    }

    internal void ReturnTempTexture(VkTextureResource texture)
    {
        texture.HasPendingColorClear = false;
        texture.HasPendingDepthClear = false;
        var key = new TempTexturePoolKey(
            texture.Desc.Width,
            texture.Desc.Height,
            texture.Desc.Format,
            texture.Desc.Usage,
            texture.Desc.SampleCount,
            texture.Desc.IncludeStencil);
        if (!_tempTexturePool.TryGetValue(key, out var list))
        {
            list = new List<PooledTempTexture>(2);
            _tempTexturePool[key] = list;
        }
        list.Add(new PooledTempTexture(texture, _trimGeneration));
        _tempPoolBytes += EstimatePooledTextureBytes(texture);
        _tempPoolCount++;
    }

    internal (long ReclaimedBytes, int ReleasedCount) TrimTempTexturePool(bool releaseAll, Func<ulong, bool> isBatchInUse)
    {
        _trimGeneration++;
        long reclaimed = 0L;
        int released = 0;
        List<TempTexturePoolKey>? emptyKeys = null;
        foreach (var (key, list) in _tempTexturePool)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var entry = list[i];
                if (isBatchInUse(entry.Texture.LastUsedInBatchSeq))
                {
                    continue;
                }
                if (!releaseAll && _trimGeneration - entry.LastTrimGeneration < IdleTempPoolTrimGenerations)
                {
                    continue;
                }
                list.RemoveAt(i);
                long estBytes = EstimatePooledTextureBytes(entry.Texture);
                _tempPoolBytes = _tempPoolBytes > estBytes ? _tempPoolBytes - estBytes : 0L;
                if (_tempPoolCount > 0)
                {
                    _tempPoolCount--;
                }
                reclaimed += estBytes;
                released++;
                retirement.DestroyTextureResource(entry.Texture);
            }
            if (list.Count == 0)
            {
                (emptyKeys ??= []).Add(key);
            }
        }
        if (emptyKeys != null)
        {
            foreach (var key in emptyKeys) _tempTexturePool.Remove(key);
        }
        return (reclaimed, released);
    }

    internal void ReleaseTempTexturePool()
    {
        foreach (var list in _tempTexturePool.Values)
        {
            for (int i = 0; i < list.Count; i++)
            {
                retirement.DestroyTextureResource(list[i].Texture);
            }
            list.Clear();
        }
        _tempTexturePool.Clear();
        _tempPoolBytes = 0L;
        _tempPoolCount = 0;
    }

    private static long EstimatePooledTextureBytes(VkTextureResource texture)
    {
        var desc = texture.Desc with { IncludeStencil = false };
        if (texture.Format.UploadTransform != CpuUploadTransform.None)
            desc = desc with { Format = PreviewTextureFormat.Rgba8Unorm };
        if (texture.Format.VkFormat == VK_FORMAT_D32_SFLOAT_S8_UINT)
            desc = desc with { Format = PreviewTextureFormat.Depth32Float, IncludeStencil = true };
        return PreviewMemoryMetrics.EstimateTextureBytes(desc);
    }

    internal ulong GetOrCreateRenderPass(RenderPassKey key)
    {
        if (_renderPasses.TryGetValue(key, out ulong existing))
        {
            return existing;
        }

        int colorCount = key.ColorCount;
        bool hasDepth = key.DepthFormat != VK_FORMAT_UNDEFINED;
        int totalAttachments = colorCount + (hasDepth ? 1 : 0);

        VkAttachmentDescription* attachments = stackalloc VkAttachmentDescription[Math.Max(1, totalAttachments)];
        VkAttachmentReference* colorRefs = stackalloc VkAttachmentReference[Math.Max(1, colorCount)];

        for (int i = 0; i < colorCount; i++)
        {
            attachments[i] = new VkAttachmentDescription
            {
                Format = key.GetColorFormat(i),
                Samples = key.SampleBits,
                LoadOp = key.ClearColorOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                StencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                StencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                InitialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                FinalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
            };
            colorRefs[i] = new VkAttachmentReference
            {
                Attachment = (uint)i,
                Layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
            };
        }

        VkAttachmentReference depthRef = default;
        if (hasDepth)
        {
            attachments[colorCount] = new VkAttachmentDescription
            {
                Format = key.DepthFormat,
                Samples = key.SampleBits,
                LoadOp = key.ClearDepthOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                StencilLoadOp = key.ClearStencilOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StencilStoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                InitialLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                FinalLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            };
            depthRef = new VkAttachmentReference
            {
                Attachment = (uint)colorCount,
                Layout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            };
        }

        var subpass = new VkSubpassDescription
        {
            PipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
            ColorAttachmentCount = (uint)colorCount,
            PColorAttachments = colorCount > 0 ? colorRefs : null,
            PDepthStencilAttachment = hasDepth ? &depthRef : null
        };

        uint srcStage = 0u;
        uint dstStage = 0u;
        uint srcAccess = 0u;
        uint dstAccess = 0u;
        if (colorCount > 0)
        {
            srcStage |= VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            dstStage |= VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            if (!key.ClearColorOnLoad)
            {
                srcAccess |= VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
                dstAccess |= VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            }
            else
            {
                dstAccess |= VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
            }
        }
        if (hasDepth)
        {
            srcStage |= VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
            dstStage |= VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT;
            if (!key.ClearDepthOnLoad || (key.DepthFormat is VK_FORMAT_D24_UNORM_S8_UINT or VK_FORMAT_D32_SFLOAT_S8_UINT && !key.ClearStencilOnLoad))
            {
                srcAccess |= VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
                dstAccess |= VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
            }
            else
            {
                dstAccess |= VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT;
            }
        }

        bool emitDependency = srcAccess != 0u;
        var dependency = new VkSubpassDependency
        {
            SrcSubpass = VK_SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask = srcStage,
            DstStageMask = dstStage,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess
        };

        var rpInfo = new VkRenderPassCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
            AttachmentCount = (uint)totalAttachments,
            PAttachments = totalAttachments > 0 ? attachments : null,
            SubpassCount = 1,
            PSubpasses = &subpass,
            DependencyCount = emitDependency ? 1u : 0u,
            PDependencies = emitDependency ? &dependency : null
        };

        ulong rp = 0;
        CheckResult(context.Api.CreateRenderPass(context.Device, &rpInfo, null, &rp), "vkCreateRenderPass");
        _renderPasses[key] = rp;
        return rp;
    }

    internal ulong GetOrCreateFramebuffer(ulong renderPass, ReadOnlySpan<ulong> attachments, uint width, uint height, uint layers)
    {
        var key = FramebufferKey.Create(renderPass, attachments, width, height, Math.Max(1u, layers));
        if (_framebufferCache.TryGetValue(key, out ulong existing))
        {
            return existing;
        }

        fixed (ulong* pAtt = attachments)
        {
            var fbInfo = new VkFramebufferCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                RenderPass = renderPass,
                AttachmentCount = (uint)attachments.Length,
                PAttachments = attachments.Length > 0 ? pAtt : null,
                Width = width,
                Height = height,
                Layers = Math.Max(1u, layers)
            };
            ulong fb = 0;
            CheckResult(context.Api.CreateFramebuffer(context.Device, &fbInfo, null, &fb), "vkCreateFramebuffer");
            _framebufferCache[key] = fb;
            FramebuffersCreated++;
            return fb;
        }
    }

    internal void InvalidateCachedFramebuffersForView(ulong imageView, ulong lastUsedBatchSeq)
    {
        if (imageView == 0 || _framebufferCache.Count == 0)
        {
            return;
        }
        _invalidated.Clear();
        foreach (var (k, fb) in _framebufferCache)
        {
            if (k.ReferencesView(imageView))
            {
                _invalidated.Add(k);
                if (fb != 0)
                {
                    retirement.Enqueue(new DeferredDestroyEntry
                    {
                        Kind = DeferredDestroyKind.Framebuffer,
                        LastUsedBatchSeq = lastUsedBatchSeq,
                        Handle = fb
                    });
                }
            }
        }
        foreach (var key in _invalidated) _framebufferCache.Remove(key);
    }

    internal void ReleaseFramebuffers()
    {
        foreach (ulong fb in _framebufferCache.Values)
            if (fb != 0) context.Api.DestroyFramebuffer(context.Device, fb, null);
        _framebufferCache.Clear();
    }

    internal void ReleaseRenderPasses()
    {
        foreach (ulong rp in _renderPasses.Values)
            if (rp != 0) context.Api.DestroyRenderPass(context.Device, rp, null);
        _renderPasses.Clear();
    }
}
