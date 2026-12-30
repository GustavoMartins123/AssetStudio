using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice : IZeroCopyPresentDevice
{
    GpuTextureHandle IZeroCopyPresentDevice.CreateExportablePresentTexture(
        int width,
        int height,
        PreviewTextureFormat format,
        PreviewZeroCopyHandleType? handleTypeOverride) =>
        CreateExportablePresentTexture(width, height, format, handleTypeOverride);

    void IZeroCopyPresentDevice.SetSharedTextureExternalSemaphoreSync(GpuTextureHandle handle, bool enabled) =>
        SetSharedTextureExternalSemaphoreSync(handle, enabled);

    void IZeroCopyPresentDevice.WaitForSharedTextureConsumer(GpuTextureHandle handle) =>
        WaitForSharedTextureConsumer(handle);
    public nint GetTextureSharedHandle(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return 0;
        }
        return (nint)tex.ExportedImage.GenerationId;
    }

    internal long GetZeroCopyGenerationId(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return 0L;
        }
        return tex.ExportedImage.GenerationId;
    }

    public bool TryExportTextureZeroCopy(GpuTextureHandle handle, out PreviewZeroCopyExportInfo exportInfo)
    {
        exportInfo = default;
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return false;
        }
        return tex.ExportedImage.TryExportHandles(_context, out exportInfo);
    }

    public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var tex))
        {
            return false;
        }
        if (tex.ExportedImage == null)
        {
            return true;
        }
        return tex.ExportedImage.State != VulkanPresentSlotState.GlConsuming;
    }

    public void ReleaseSharedTexture(GpuTextureHandle handle) => PrepareSharedTextureForPresent(handle);

    internal void SetSharedTextureExternalSemaphoreSync(GpuTextureHandle handle, bool enabled)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return;
        }
        var exp = tex.ExportedImage;
        if (!enabled)
        {
            WaitForSharedTextureConsumer(handle);
            exp.DisableExternalSemaphoreSync();
        }
        else if (exp.HasExternalSemaphores && !exp.RenderFinishedSemaphorePendingWait)
        {
            exp.ExternalSemaphoreSyncActive = true;
        }
    }

    public void FlushSharedTextureForFenceConsumer(GpuTextureHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var tex))
        {
            return;
        }
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }
        MaterializePendingClear(tex);
        var exp = tex.ExportedImage;
        bool needBatchFlush = _batch.IsOpen && (tex.LastUsedInBatchSeq == _batch.Sequence || (exp != null && exp.ExternalWaitBatch == _batch.Sequence));
        if (needBatchFlush)
        {
            FlushPendingCommands();
        }
        _context.WaitForBatchSequence(tex.LastUsedInBatchSeq);
        if (exp != null)
        {
            if (exp.ExternalWaitBatch != 0)
            {
                _context.WaitForCoveringBatchSequence(exp.ExternalWaitBatch);
            }
            if (exp.RenderFinishedSemaphorePendingWait)
            {
                EnqueuePresentationWait(exp, exp.RenderFinishedSemaphore);
                exp.RenderFinishedSemaphorePendingWait = false;
            }
            exp.DisableExternalSemaphoreSync();
        }
    }

    public void PrepareSharedTextureForPresent(GpuTextureHandle handle) => SubmitSharedTextureForPresent(handle);

    private void EnqueuePresentationWait(VulkanExportedImageResource image, ulong semaphore)
    {
        _context.EnqueueSemaphoreWait(semaphore, _batch.Sequence);
        image.ExternalWaitBatch = _batch.Sequence;
    }

    internal void WaitForSharedTextureConsumer(GpuTextureHandle handle) =>
        _ = WaitForSharedTextureConsumerIfNeeded(handle);

    internal bool WaitForSharedTextureConsumerIfNeeded(GpuTextureHandle handle)
    {
        var exp = _resources.GetTexture(handle).ExportedImage
            ?? throw new InvalidOperationException("The Vulkan present texture is not exportable.");
        if (!exp.AwaitPresentCompleteSemaphore) return false;
        EnqueuePresentationWait(exp, exp.PresentCompleteSemaphore);
        exp.AwaitPresentCompleteSemaphore = false;
        return true;
    }

    internal void DiscardSharedTexturePresentation(GpuTextureHandle handle) =>
        _ = DiscardSharedTexturePresentationAndCheckWait(handle);

    internal bool DiscardSharedTexturePresentationAndCheckWait(GpuTextureHandle handle)
    {
        var exp = _resources.GetTexture(handle).ExportedImage
            ?? throw new InvalidOperationException("The Vulkan present texture is not exportable.");
        bool waited = false;
        if (exp.RenderFinishedSemaphorePendingWait)
        {
            EnqueuePresentationWait(exp, exp.RenderFinishedSemaphore);
            exp.RenderFinishedSemaphorePendingWait = false;
            waited = true;
        }
        exp.State = VulkanPresentSlotState.Idle;
        return waited;
    }

    internal bool SubmitSharedTextureForPresent(GpuTextureHandle handle)
    {
        var tex = _resources.GetTexture(handle);
        var exp = tex.ExportedImage
            ?? throw new InvalidOperationException("The Vulkan present texture is not exportable.");
        if (exp.CanUseExternalSemaphoreSync && exp.RenderFinishedSemaphorePendingWait)
            throw new InvalidOperationException("The previous Vulkan presentation is still pending.");
        if (tex.IsUsedByCompute(_compute.PendingBufferSequence) || AnyPendingClearUsedByCompute())
        {
            WaitForCompute();
        }
        MaterializeAllPendingClears();
        nint cmd = EnsureBatchRecording();
        EndActiveRenderPass();

        _context.TransitionImageLayout(
            cmd,
            tex.Image,
            tex.Format.AspectMask,
            tex.CurrentLayout,
            VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            (uint)tex.Desc.MipLevels,
            tex.ArrayLayers);
        tex.CurrentLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        tex.LastUsedInBatchSeq = _batch.Sequence;

        bool useSemaphores = exp.CanUseExternalSemaphoreSync;
        ulong waitSem = useSemaphores && exp.AwaitPresentCompleteSemaphore ? exp.PresentCompleteSemaphore : 0UL;
        ulong signalSem = useSemaphores ? exp.RenderFinishedSemaphore : 0UL;

        _batch.Submit(!useSemaphores, waitSem, signalSem);

        if (waitSem != 0UL)
        {
            exp.AwaitPresentCompleteSemaphore = false;
        }
        if (signalSem != 0UL)
        {
            exp.RenderFinishedSemaphorePendingWait = true;
        }
        exp.State = VulkanPresentSlotState.VulkanSubmitted;

        RetireBatch();
        return useSemaphores;
    }

    public void CompleteSharedTexturePresent(GpuTextureHandle handle) =>
        CompleteSharedTexturePresent(handle, consumerSignaledExternalSemaphore: false);

    public void CompleteSharedTexturePresent(GpuTextureHandle handle, bool consumerSignaledExternalSemaphore)
    {
        if (_disposed || !handle.IsValid || !_resources.Textures.TryGetValue(handle.Id, out var tex) || tex.ExportedImage == null)
        {
            return;
        }
        var exp = tex.ExportedImage;
        exp.State = VulkanPresentSlotState.GlSignaled;
        if (consumerSignaledExternalSemaphore && exp.CanUseExternalSemaphoreSync)
        {
            exp.RenderFinishedSemaphorePendingWait = false;
            exp.AwaitPresentCompleteSemaphore = true;
        }
        else
        {
            exp.DisableExternalSemaphoreSync();
        }
    }

    internal GpuTextureHandle CreateExportablePresentTexture(
        int width,
        int height,
        PreviewTextureFormat format = PreviewTextureFormat.Rgba8Unorm,
        PreviewZeroCopyHandleType? handleTypeOverride = null)
    {
        var desc = new PreviewTextureDesc(
            Width: width,
            Height: height,
            Format: format,
            Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
            SharedKeyedMutex: true);
        var res = CreateTextureResourceInternal(desc, default, default, handleTypeOverride);
        int id = _resources.NextHandleId++;
        _resources.Textures.Add(id, res);
        return new GpuTextureHandle(id);
    }
}
