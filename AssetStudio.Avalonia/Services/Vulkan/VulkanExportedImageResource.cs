#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Per-image Vulkan external memory and optional external semaphore state attached to an
/// exportable <see cref="VulkanPreviewDevice"/> render target.
/// </summary>
internal sealed unsafe class VulkanExportedImageResource
{
    private static long s_nextGenerationId;

    internal VulkanExportedImageResource(
        ulong image,
        ulong memory,
        ulong allocationSize,
        uint memoryTypeIndex,
        ulong memoryOffset,
        uint rowPitchBytes,
        int width,
        int height,
        PreviewTextureFormat format,
        PreviewZeroCopyHandleType handleType,
        uint vkMemoryHandleTypeBit,
        bool dedicatedAllocation,
        bool linearTiling,
        ulong renderFinishedSemaphore,
        ulong presentCompleteSemaphore,
        uint vkSemaphoreHandleTypeBit)
    {
        GenerationId = Interlocked.Increment(ref s_nextGenerationId);
        Image = image;
        Memory = memory;
        AllocationSize = allocationSize;
        MemoryTypeIndex = memoryTypeIndex;
        MemoryOffset = memoryOffset;
        RowPitchBytes = rowPitchBytes;
        Width = width;
        Height = height;
        Format = format;
        HandleType = handleType;
        VkMemoryHandleTypeBit = vkMemoryHandleTypeBit;
        DedicatedAllocation = dedicatedAllocation;
        LinearTiling = linearTiling;
        RenderFinishedSemaphore = renderFinishedSemaphore;
        PresentCompleteSemaphore = presentCompleteSemaphore;
        VkSemaphoreHandleTypeBit = vkSemaphoreHandleTypeBit;
        ExternalSemaphoreSyncActive = renderFinishedSemaphore != 0 && presentCompleteSemaphore != 0;
    }

    internal long GenerationId { get; }
    internal ulong Image { get; }
    internal ulong Memory { get; }
    internal ulong AllocationSize { get; }
    internal uint MemoryTypeIndex { get; }
    internal ulong MemoryOffset { get; }
    internal uint RowPitchBytes { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal PreviewTextureFormat Format { get; }
    internal PreviewZeroCopyHandleType HandleType { get; }
    internal uint VkMemoryHandleTypeBit { get; }
    internal bool DedicatedAllocation { get; }
    internal bool LinearTiling { get; }
    internal ulong RenderFinishedSemaphore { get; private set; }
    internal ulong PresentCompleteSemaphore { get; private set; }
    internal uint VkSemaphoreHandleTypeBit { get; }
    internal bool HasExternalSemaphores => RenderFinishedSemaphore != 0 && PresentCompleteSemaphore != 0;
    internal bool ExternalSemaphoreSyncActive { get; set; }
    internal bool CanUseExternalSemaphoreSync => HasExternalSemaphores && ExternalSemaphoreSyncActive;
    internal bool RenderFinishedSemaphorePendingWait { get; set; }
    internal bool AwaitPresentCompleteSemaphore { get; set; }

    // Queue waits without a fence are covered by the next primary submission, including
    // when a discard and a later resize happen in different calls to the present ring.
    internal ulong ExternalWaitBatch { get; set; }
    internal VulkanPresentSlotState State { get; set; } = VulkanPresentSlotState.Idle;
    internal bool IsDisposed { get; private set; }

    internal void DisableExternalSemaphoreSync()
    {
        ExternalSemaphoreSyncActive = false;
        AwaitPresentCompleteSemaphore = false;
    }

    internal bool TryExportHandles(VulkanContext ctx, out PreviewZeroCopyExportInfo exportInfo)
    {
        exportInfo = default;
        if (IsDisposed || Memory == 0 || HandleType == PreviewZeroCopyHandleType.None)
        {
            return false;
        }

        nint invalidSentinel = HandleType is PreviewZeroCopyHandleType.VulkanOpaqueFd or PreviewZeroCopyHandleType.VulkanDmaBufFd
            ? -1
            : 0;
        nint memHandle = invalidSentinel;
        nint readySemHandle = invalidSentinel;
        nint completeSemHandle = invalidSentinel;
        bool hasReadySem = false;
        bool hasCompleteSem = false;

        try
        {
            if (HandleType is PreviewZeroCopyHandleType.VulkanOpaqueFd or PreviewZeroCopyHandleType.VulkanDmaBufFd)
            {
                if (ctx.Api.GetMemoryFdKHR == null)
                {
                    return false;
                }

                var memInfo = new VkMemoryGetFdInfoKHR
                {
                    SType = VK_STRUCTURE_TYPE_MEMORY_GET_FD_INFO_KHR,
                    Memory = Memory,
                    HandleType = VkMemoryHandleTypeBit
                };
                int fd = -1;
                int res = ctx.Api.GetMemoryFdKHR(ctx.Device, &memInfo, &fd);
                if (res != VK_SUCCESS || fd < 0)
                {
                    return false;
                }
                memHandle = fd;
                VulkanZeroCopyHandleTracker.RecordExported();

                if (CanUseExternalSemaphoreSync && ctx.Api.GetSemaphoreFdKHR != null && VkSemaphoreHandleTypeBit != 0)
                {
                    var readyInfo = new VkSemaphoreGetFdInfoKHR
                    {
                        SType = VK_STRUCTURE_TYPE_SEMAPHORE_GET_FD_INFO_KHR,
                        Semaphore = RenderFinishedSemaphore,
                        HandleType = VkSemaphoreHandleTypeBit
                    };
                    int readyFd = -1;
                    if (ctx.Api.GetSemaphoreFdKHR(ctx.Device, &readyInfo, &readyFd) == VK_SUCCESS && readyFd >= 0)
                    {
                        readySemHandle = readyFd;
                        hasReadySem = true;
                        VulkanZeroCopyHandleTracker.RecordExported();

                        var completeInfo = new VkSemaphoreGetFdInfoKHR
                        {
                            SType = VK_STRUCTURE_TYPE_SEMAPHORE_GET_FD_INFO_KHR,
                            Semaphore = PresentCompleteSemaphore,
                            HandleType = VkSemaphoreHandleTypeBit
                        };
                        int completeFd = -1;
                        if (ctx.Api.GetSemaphoreFdKHR(ctx.Device, &completeInfo, &completeFd) == VK_SUCCESS && completeFd >= 0)
                        {
                            completeSemHandle = completeFd;
                            hasCompleteSem = true;
                            VulkanZeroCopyHandleTracker.RecordExported();
                        }
                        else
                        {
                            VulkanZeroCopyHandleTracker.CloseNativeHandle(HandleType, readySemHandle);
                            readySemHandle = invalidSentinel;
                            hasReadySem = false;
                        }
                    }
                }
            }
            else if (HandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32)
            {
                if (ctx.Api.GetMemoryWin32HandleKHR == null)
                {
                    return false;
                }

                var memInfo = new VkMemoryGetWin32HandleInfoKHR
                {
                    SType = VK_STRUCTURE_TYPE_MEMORY_GET_WIN32_HANDLE_INFO_KHR,
                    Memory = Memory,
                    HandleType = VkMemoryHandleTypeBit
                };
                nint ntHandle = 0;
                int res = ctx.Api.GetMemoryWin32HandleKHR(ctx.Device, &memInfo, &ntHandle);
                if (res != VK_SUCCESS || ntHandle == 0 || ntHandle == -1)
                {
                    return false;
                }
                memHandle = ntHandle;
                VulkanZeroCopyHandleTracker.RecordExported();

                if (CanUseExternalSemaphoreSync && ctx.Api.GetSemaphoreWin32HandleKHR != null && VkSemaphoreHandleTypeBit != 0)
                {
                    var readyInfo = new VkSemaphoreGetWin32HandleInfoKHR
                    {
                        SType = VK_STRUCTURE_TYPE_SEMAPHORE_GET_WIN32_HANDLE_INFO_KHR,
                        Semaphore = RenderFinishedSemaphore,
                        HandleType = VkSemaphoreHandleTypeBit
                    };
                    nint readyNt = 0;
                    if (ctx.Api.GetSemaphoreWin32HandleKHR(ctx.Device, &readyInfo, &readyNt) == VK_SUCCESS && readyNt != 0 && readyNt != -1)
                    {
                        readySemHandle = readyNt;
                        hasReadySem = true;
                        VulkanZeroCopyHandleTracker.RecordExported();

                        var completeInfo = new VkSemaphoreGetWin32HandleInfoKHR
                        {
                            SType = VK_STRUCTURE_TYPE_SEMAPHORE_GET_WIN32_HANDLE_INFO_KHR,
                            Semaphore = PresentCompleteSemaphore,
                            HandleType = VkSemaphoreHandleTypeBit
                        };
                        nint completeNt = 0;
                        if (ctx.Api.GetSemaphoreWin32HandleKHR(ctx.Device, &completeInfo, &completeNt) == VK_SUCCESS && completeNt != 0 && completeNt != -1)
                        {
                            completeSemHandle = completeNt;
                            hasCompleteSem = true;
                            VulkanZeroCopyHandleTracker.RecordExported();
                        }
                        else
                        {
                            VulkanZeroCopyHandleTracker.CloseNativeHandle(HandleType, readySemHandle);
                            readySemHandle = invalidSentinel;
                            hasReadySem = false;
                        }
                    }
                }
            }
            else
            {
                return false;
            }

            if (CanUseExternalSemaphoreSync && (!hasReadySem || !hasCompleteSem))
                throw new InvalidOperationException("Vulkan could not export the viewport semaphores.");

            exportInfo = new PreviewZeroCopyExportInfo(
                HandleType: HandleType,
                MemoryHandle: memHandle,
                AllocationSize: AllocationSize,
                Width: Width,
                Height: Height,
                Format: Format,
                DedicatedAllocation: DedicatedAllocation,
                LinearTiling: LinearTiling,
                HasReadySemaphore: hasReadySem,
                ReadySemaphoreHandle: readySemHandle,
                HasCompleteSemaphore: hasCompleteSem,
                CompleteSemaphoreHandle: completeSemHandle,
                MemoryOffset: MemoryOffset,
                RowPitchBytes: RowPitchBytes,
                DrmFormatModifier: 0UL,
                HandleOwnershipTransfersOnGlImport: HandleType == PreviewZeroCopyHandleType.VulkanOpaqueFd,
                GenerationId: GenerationId);
            return true;
        }
        catch
        {
            if (hasCompleteSem) VulkanZeroCopyHandleTracker.CloseNativeHandle(HandleType, completeSemHandle);
            if (hasReadySem) VulkanZeroCopyHandleTracker.CloseNativeHandle(HandleType, readySemHandle);
            if (VulkanZeroCopyHandleTracker.IsValidHandle(HandleType, memHandle))
            {
                VulkanZeroCopyHandleTracker.CloseNativeHandle(HandleType, memHandle);
            }
            exportInfo = default;
            return false;
        }
    }

    internal void DestroySyncObjects(VulkanContext ctx)
    {
        if (IsDisposed)
        {
            return;
        }
        IsDisposed = true;
        AwaitPresentCompleteSemaphore = false;
        State = VulkanPresentSlotState.Idle;

        if (ctx.Device != 0)
        {
            if (RenderFinishedSemaphore != 0)
            {
                ctx.Api.DestroySemaphore(ctx.Device, RenderFinishedSemaphore, null);
                RenderFinishedSemaphore = 0;
            }
            if (PresentCompleteSemaphore != 0)
            {
                ctx.Api.DestroySemaphore(ctx.Device, PresentCompleteSemaphore, null);
                PresentCompleteSemaphore = 0;
            }
        }
    }
}
