#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal enum VulkanPresentSlotState
{
    Idle = 0,
    VulkanSubmitted = 1,
    GlConsuming = 2,
    GlSignaled = 3
}

internal sealed class VulkanPresentBusyException()
    : InvalidOperationException("Vulkan presentation is waiting for the viewport to release a frame.");

internal sealed record VulkanZeroCopyCapabilities(
    bool IsSupported,
    PreviewZeroCopyHandleType PrimaryHandleType,
    uint VkMemoryHandleTypeBit,
    bool SupportsDmaBufExport,
    bool SupportsExternalSemaphores,
    uint VkSemaphoreHandleTypeBit,
    bool RequiresDedicatedAllocation,
    bool UsesLinearTiling,
    byte[] DeviceUuid,
    byte[] DriverUuid,
    long DeviceLuid,
    bool DeviceLuidValid,
    string? UnavailableReason)
{
    internal static VulkanZeroCopyCapabilities Unsupported(string reason) => new(
        IsSupported: false,
        PrimaryHandleType: PreviewZeroCopyHandleType.None,
        VkMemoryHandleTypeBit: 0u,
        SupportsDmaBufExport: false,
        SupportsExternalSemaphores: false,
        VkSemaphoreHandleTypeBit: 0u,
        RequiresDedicatedAllocation: false,
        UsesLinearTiling: false,
        DeviceUuid: Array.Empty<byte>(),
        DriverUuid: Array.Empty<byte>(),
        DeviceLuid: 0L,
        DeviceLuidValid: false,
        UnavailableReason: reason);
}

internal readonly record struct VulkanZeroCopyHandleSnapshot(
    long TotalExported,
    long TotalClosed,
    long TotalTransferredToGl,
    long ActiveUnclosed)
{
    internal long NetOutstanding => ActiveUnclosed;
}

internal readonly record struct VulkanZeroCopyFramePacket(
    long GenerationId,
    int SlotIndex,
    int Width,
    int Height,
    PreviewTextureFormat Format,
    bool IsZeroCopy,
    bool UsesExternalSemaphores,
    GpuTextureHandle VulkanTexture,
    byte[]? FallbackRgbaPixels,
    string? FallbackReason,
    long GpuToCpuBytesCopiedThisFrame,
    long FrameSequence = 0);

internal sealed record VulkanZeroCopyTelemetry(
    bool IsZeroCopyActive,
    PreviewZeroCopyHandleType HandleType,
    bool UsesExternalSemaphores,
    string? FallbackReason,
    long ZeroCopyFramesPresented,
    long FallbackReadbackFramesPresented,
    long TotalGpuToCpuBytesCopied,
    long ResizeReallocations,
    long RingBufferAllocations,
    VulkanZeroCopyHandleSnapshot Handles);

/// <summary>
/// Deterministic OS handle lifecycle tracker and closer for exported Vulkan external memory
/// and semaphore handles (Win32 NT <c>HANDLE</c> via <c>CloseHandle</c>, POSIX <c>fd</c> via <c>close</c>).
/// Guarantees zero leaked OS handles across resize, fallback, error, and disposal paths.
/// </summary>
internal static class VulkanZeroCopyHandleTracker
{
    private static long _totalExported;
    private static long _totalClosed;
    private static long _totalTransferredToGl;
    private static long _activeUnclosed;

    internal static VulkanZeroCopyHandleSnapshot CaptureSnapshot() => new(
        TotalExported: Volatile.Read(ref _totalExported),
        TotalClosed: Volatile.Read(ref _totalClosed),
        TotalTransferredToGl: Volatile.Read(ref _totalTransferredToGl),
        ActiveUnclosed: Volatile.Read(ref _activeUnclosed));

    internal static void RecordExported()
    {
        Interlocked.Increment(ref _totalExported);
        Interlocked.Increment(ref _activeUnclosed);
    }

    internal static void RecordTransferredToGl()
    {
        Interlocked.Increment(ref _totalTransferredToGl);
        Interlocked.Decrement(ref _activeUnclosed);
    }

    internal static bool IsValidHandle(PreviewZeroCopyHandleType handleType, nint handle) => handleType switch
    {
        PreviewZeroCopyHandleType.None => false,
        PreviewZeroCopyHandleType.VulkanOpaqueFd or PreviewZeroCopyHandleType.VulkanDmaBufFd => handle >= 0,
        _ => handle != 0 && handle != -1
    };

    internal static bool CloseNativeHandle(PreviewZeroCopyHandleType handleType, nint handle)
    {
        if (!IsValidHandle(handleType, handle))
        {
            return false;
        }

        bool closed;
        if (handleType is PreviewZeroCopyHandleType.VulkanOpaqueFd or PreviewZeroCopyHandleType.VulkanDmaBufFd)
        {
            closed = OperatingSystem.IsLinux() && PosixClose((int)handle) == 0;
        }
        else
        {
            closed = OperatingSystem.IsWindows() && Win32CloseHandle(handle);
        }

        Interlocked.Increment(ref _totalClosed);
        Interlocked.Decrement(ref _activeUnclosed);
        return closed;
    }

    internal static void CloseExportInfoHandles(
        ref PreviewZeroCopyExportInfo export,
        bool memoryTransferredToGl = false,
        bool readySemaphoreTransferredToGl = false,
        bool completeSemaphoreTransferredToGl = false)
    {
        var handleType = export.HandleType;
        nint invalidSentinel = handleType is PreviewZeroCopyHandleType.VulkanOpaqueFd or PreviewZeroCopyHandleType.VulkanDmaBufFd
            ? -1
            : 0;

        if (IsValidHandle(handleType, export.MemoryHandle))
        {
            if (memoryTransferredToGl)
            {
                RecordTransferredToGl();
            }
            else
            {
                CloseNativeHandle(handleType, export.MemoryHandle);
            }
        }

        if (export.HasReadySemaphore && IsValidHandle(handleType, export.ReadySemaphoreHandle))
        {
            if (readySemaphoreTransferredToGl)
            {
                RecordTransferredToGl();
            }
            else
            {
                CloseNativeHandle(handleType, export.ReadySemaphoreHandle);
            }
        }

        if (export.HasCompleteSemaphore && IsValidHandle(handleType, export.CompleteSemaphoreHandle))
        {
            if (completeSemaphoreTransferredToGl)
            {
                RecordTransferredToGl();
            }
            else
            {
                CloseNativeHandle(handleType, export.CompleteSemaphoreHandle);
            }
        }

        export = export with
        {
            MemoryHandle = invalidSentinel,
            HasReadySemaphore = false,
            ReadySemaphoreHandle = invalidSentinel,
            HasCompleteSemaphore = false,
            CompleteSemaphoreHandle = invalidSentinel
        };
    }

    internal static int GetCurrentProcessOsHandleCount()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                return Directory.GetFileSystemEntries("/proc/self/fd").Length;
            }
            catch
            {
                return -1;
            }
        }

        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            return proc.HandleCount;
        }
        catch
        {
            return -1;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Win32CloseHandle(nint hObject);

    [DllImport("libc", EntryPoint = "close", ExactSpelling = true, SetLastError = true)]
    private static extern int PosixClose(int fd);
}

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

/// <summary>
/// Genuine Vulkan external memory and external semaphore capability probe and exportable
/// render-target allocator (<c>VK_KHR_external_memory_fd</c> / <c>VK_EXT_external_memory_dma_buf</c>
/// on Linux, <c>VK_KHR_external_memory_win32</c> on Windows).
/// </summary>
internal static unsafe class VulkanZeroCopyInterop
{
    private const uint ExportableColorUsage =
        VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT |
        VK_IMAGE_USAGE_SAMPLED_BIT |
        VK_IMAGE_USAGE_TRANSFER_SRC_BIT |
        VK_IMAGE_USAGE_TRANSFER_DST_BIT;

    internal static void QueryPhysicalDeviceIdentity(
        InstanceDispatch inst,
        nint physicalDevice,
        out byte[] deviceUuid,
        out byte[] driverUuid,
        out long deviceLuid,
        out bool deviceLuidValid)
    {
        deviceUuid = Array.Empty<byte>();
        driverUuid = Array.Empty<byte>();
        deviceLuid = 0L;
        deviceLuidValid = false;

        if (inst.GetPhysicalDeviceProperties2 == null || physicalDevice == 0)
        {
            return;
        }

        var idProps = new VkPhysicalDeviceIDProperties
        {
            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES
        };
        var props2 = new VkPhysicalDeviceProperties2
        {
            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
            PNext = &idProps
        };
        inst.GetPhysicalDeviceProperties2(physicalDevice, &props2);

        var devUuid = new byte[16];
        var drvUuid = new byte[16];
        for (int i = 0; i < 16; i++)
        {
            devUuid[i] = idProps.DeviceUUID[i];
            drvUuid[i] = idProps.DriverUUID[i];
        }
        deviceUuid = devUuid;
        driverUuid = drvUuid;

        if (idProps.DeviceLUIDValid != 0)
        {
            deviceLuidValid = true;
            deviceLuid = MemoryMarshal.Read<long>(new ReadOnlySpan<byte>(idProps.DeviceLUID, 8));
        }
    }

    internal static VulkanZeroCopyCapabilities ProbeCapabilities(
        InstanceDispatch inst,
        nint physicalDevice,
        DeviceDispatch dev,
        IReadOnlySet<string> enabledDeviceExtensions,
        bool disabledByOption)
    {
        QueryPhysicalDeviceIdentity(inst, physicalDevice, out byte[] deviceUuid, out byte[] driverUuid, out long deviceLuid, out bool deviceLuidValid);

        if (disabledByOption)
        {
            return new VulkanZeroCopyCapabilities(
                IsSupported: false,
                PrimaryHandleType: PreviewZeroCopyHandleType.None,
                VkMemoryHandleTypeBit: 0u,
                SupportsDmaBufExport: false,
                SupportsExternalSemaphores: false,
                VkSemaphoreHandleTypeBit: 0u,
                RequiresDedicatedAllocation: false,
                UsesLinearTiling: false,
                DeviceUuid: deviceUuid,
                DriverUuid: driverUuid,
                DeviceLuid: deviceLuid,
                DeviceLuidValid: deviceLuidValid,
                UnavailableReason: "Vulkan zero-copy presentation disabled by VulkanContextOptions.DisableZeroCopyPresentation.");
        }

        if (inst.GetPhysicalDeviceImageFormatProperties2 == null)
        {
            return VulkanZeroCopyCapabilities.Unsupported(
                "Physical device does not expose vkGetPhysicalDeviceImageFormatProperties2.");
        }

        if (OperatingSystem.IsWindows())
        {
            if (!enabledDeviceExtensions.Contains(VK_KHR_EXTERNAL_MEMORY_WIN32_EXTENSION_NAME) ||
                dev.GetMemoryWin32HandleKHR == null)
            {
                return VulkanZeroCopyCapabilities.Unsupported(
                    "Vulkan device does not support VK_KHR_external_memory_win32.");
            }

            if (!ProbeExportableImageFormat(
                    inst,
                    physicalDevice,
                    VK_FORMAT_R8G8B8A8_UNORM,
                    VK_IMAGE_TILING_OPTIMAL,
                    VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT,
                    out bool requiresDedicated))
            {
                return VulkanZeroCopyCapabilities.Unsupported(
                    "Physical device rejected RGBA8 OPTIMAL export for VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT.");
            }

            bool supportsSem = enabledDeviceExtensions.Contains(VK_KHR_EXTERNAL_SEMAPHORE_WIN32_EXTENSION_NAME)
                && dev.GetSemaphoreWin32HandleKHR != null
                && ProbeExportableSemaphore(inst, physicalDevice, VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_WIN32_BIT);

            return new VulkanZeroCopyCapabilities(
                IsSupported: true,
                PrimaryHandleType: PreviewZeroCopyHandleType.VulkanOpaqueWin32,
                VkMemoryHandleTypeBit: VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT,
                SupportsDmaBufExport: false,
                SupportsExternalSemaphores: supportsSem,
                VkSemaphoreHandleTypeBit: supportsSem ? VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_WIN32_BIT : 0u,
                RequiresDedicatedAllocation: requiresDedicated,
                UsesLinearTiling: false,
                DeviceUuid: deviceUuid,
                DriverUuid: driverUuid,
                DeviceLuid: deviceLuid,
                DeviceLuidValid: deviceLuidValid,
                UnavailableReason: null);
        }

        if (OperatingSystem.IsLinux())
        {
            if (!enabledDeviceExtensions.Contains(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME) ||
                dev.GetMemoryFdKHR == null)
            {
                return VulkanZeroCopyCapabilities.Unsupported(
                    "Vulkan device does not support VK_KHR_external_memory_fd.");
            }

            bool opaqueOptimal = ProbeExportableImageFormat(
                inst,
                physicalDevice,
                VK_FORMAT_R8G8B8A8_UNORM,
                VK_IMAGE_TILING_OPTIMAL,
                VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT,
                out bool opaqueOptDedicated);

            bool opaqueLinDedicated = false;
            bool opaqueLinear = !opaqueOptimal && ProbeExportableImageFormat(
                inst,
                physicalDevice,
                VK_FORMAT_R8G8B8A8_UNORM,
                VK_IMAGE_TILING_LINEAR,
                VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT,
                out opaqueLinDedicated);

            bool dmaBufDedicated = false;
            bool dmaBufExport = enabledDeviceExtensions.Contains(VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME)
                && ProbeExportableImageFormat(
                    inst,
                    physicalDevice,
                    VK_FORMAT_R8G8B8A8_UNORM,
                    VK_IMAGE_TILING_LINEAR,
                    VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT,
                    out dmaBufDedicated);

            if (!opaqueOptimal && !opaqueLinear && !dmaBufExport)
            {
                return VulkanZeroCopyCapabilities.Unsupported(
                    "Physical device rejected RGBA8 export for both OPAQUE_FD and DMA_BUF handle types.");
            }

            bool supportsSem = enabledDeviceExtensions.Contains(VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME)
                && dev.GetSemaphoreFdKHR != null
                && ProbeExportableSemaphore(inst, physicalDevice, VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT);

            PreviewZeroCopyHandleType primaryType = (opaqueOptimal || opaqueLinear)
                ? PreviewZeroCopyHandleType.VulkanOpaqueFd
                : PreviewZeroCopyHandleType.VulkanDmaBufFd;
            uint vkHandleBit = primaryType == PreviewZeroCopyHandleType.VulkanOpaqueFd
                ? VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT
                : VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT;
            bool linearTiling = primaryType == PreviewZeroCopyHandleType.VulkanDmaBufFd || (!opaqueOptimal && opaqueLinear);
            bool reqDedicated = primaryType == PreviewZeroCopyHandleType.VulkanOpaqueFd
                ? (opaqueOptimal ? opaqueOptDedicated : opaqueLinDedicated)
                : dmaBufDedicated;

            return new VulkanZeroCopyCapabilities(
                IsSupported: true,
                PrimaryHandleType: primaryType,
                VkMemoryHandleTypeBit: vkHandleBit,
                SupportsDmaBufExport: dmaBufExport,
                SupportsExternalSemaphores: supportsSem,
                VkSemaphoreHandleTypeBit: supportsSem ? VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT : 0u,
                RequiresDedicatedAllocation: reqDedicated,
                UsesLinearTiling: linearTiling,
                DeviceUuid: deviceUuid,
                DriverUuid: driverUuid,
                DeviceLuid: deviceLuid,
                DeviceLuidValid: deviceLuidValid,
                UnavailableReason: null);
        }

        return VulkanZeroCopyCapabilities.Unsupported(
            "Vulkan external memory zero-copy interop is only supported on Windows and Linux.");
    }

    internal static bool ProbeExportableImageFormat(
        InstanceDispatch inst,
        nint physicalDevice,
        uint vkFormat,
        uint tiling,
        uint externalHandleTypeBit,
        out bool requiresDedicatedAllocation)
    {
        requiresDedicatedAllocation = false;
        if (inst.GetPhysicalDeviceImageFormatProperties2 == null || externalHandleTypeBit == 0)
        {
            return false;
        }

        var extInfo = new VkPhysicalDeviceExternalImageFormatInfo
        {
            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_IMAGE_FORMAT_INFO,
            HandleType = externalHandleTypeBit
        };
        var fmtInfo = new VkPhysicalDeviceImageFormatInfo2
        {
            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_IMAGE_FORMAT_INFO_2,
            PNext = &extInfo,
            Format = vkFormat,
            Type = VK_IMAGE_TYPE_2D,
            Tiling = tiling,
            Usage = ExportableColorUsage,
            Flags = 0u
        };
        var extProps = new VkExternalImageFormatProperties
        {
            SType = VK_STRUCTURE_TYPE_EXTERNAL_IMAGE_FORMAT_PROPERTIES
        };
        var fmtProps = new VkImageFormatProperties2
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_FORMAT_PROPERTIES_2,
            PNext = &extProps
        };

        int res = inst.GetPhysicalDeviceImageFormatProperties2(physicalDevice, &fmtInfo, &fmtProps);
        if (res != VK_SUCCESS)
        {
            return false;
        }

        uint features = extProps.ExternalMemoryProperties.ExternalMemoryFeatures;
        if ((features & VK_EXTERNAL_MEMORY_FEATURE_EXPORTABLE_BIT) == 0)
        {
            return false;
        }

        requiresDedicatedAllocation = (features & VK_EXTERNAL_MEMORY_FEATURE_DEDICATED_ONLY_BIT) != 0;
        return true;
    }

    internal static bool ProbeExportableSemaphore(
        InstanceDispatch inst,
        nint physicalDevice,
        uint externalSemaphoreHandleTypeBit)
    {
        if (inst.GetPhysicalDeviceExternalSemaphoreProperties == null || externalSemaphoreHandleTypeBit == 0)
        {
            return false;
        }

        var semInfo = new VkPhysicalDeviceExternalSemaphoreInfo
        {
            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_SEMAPHORE_INFO,
            HandleType = externalSemaphoreHandleTypeBit
        };
        var semProps = new VkExternalSemaphoreProperties
        {
            SType = VK_STRUCTURE_TYPE_EXTERNAL_SEMAPHORE_PROPERTIES
        };
        inst.GetPhysicalDeviceExternalSemaphoreProperties(physicalDevice, &semInfo, &semProps);
        return (semProps.ExternalSemaphoreFeatures & VK_EXTERNAL_SEMAPHORE_FEATURE_EXPORTABLE_BIT) != 0;
    }

    internal static VulkanExportedImageResource CreateExportableImage(
        VulkanContext ctx,
        in VkImageCreateInfo baseInfo,
        int width,
        int height,
        PreviewTextureFormat format,
        PreviewZeroCopyHandleType? handleTypeOverride = null)
    {
        var zc = ctx.ZeroCopyCapabilities;
        if (!zc.IsSupported)
        {
            throw new NotSupportedException(zc.UnavailableReason ?? "Vulkan zero-copy presentation is unavailable on this device.");
        }

        PreviewZeroCopyHandleType handleType = handleTypeOverride ?? zc.PrimaryHandleType;
        uint vkHandleBit;
        bool linearTiling;
        if (handleType == PreviewZeroCopyHandleType.VulkanDmaBufFd)
        {
            if (!zc.SupportsDmaBufExport)
            {
                throw new NotSupportedException("Vulkan device does not support DMA-BUF image export.");
            }
            vkHandleBit = VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT;
            linearTiling = true;
        }
        else if (handleType == zc.PrimaryHandleType)
        {
            vkHandleBit = zc.VkMemoryHandleTypeBit;
            linearTiling = zc.UsesLinearTiling;
        }
        else
        {
            throw new NotSupportedException($"Vulkan device does not support zero-copy handle type {handleType}.");
        }

        var extImageInfo = new VkExternalMemoryImageCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO,
            PNext = baseInfo.PNext,
            HandleTypes = vkHandleBit
        };

        VkImageCreateInfo createInfo = baseInfo;
        createInfo.PNext = &extImageInfo;
        createInfo.Tiling = linearTiling ? VK_IMAGE_TILING_LINEAR : VK_IMAGE_TILING_OPTIMAL;

        ulong image = 0;
        ulong memory = 0;
        ulong renderFinishedSem = 0;
        ulong presentCompleteSem = 0;

        try
        {
            CheckResult(ctx.Api.CreateImage(ctx.Device, &createInfo, null, &image), "vkCreateImage(Exportable)");

            VkMemoryRequirements memReq = default;
            bool useDedicated = zc.RequiresDedicatedAllocation || true; // Always dedicate single exportable present images for GL_EXT_memory_object
            if (ctx.Api.GetImageMemoryRequirements2 != null)
            {
                var dedicatedReq = new VkMemoryDedicatedRequirements
                {
                    SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_REQUIREMENTS
                };
                var reqInfo = new VkImageMemoryRequirementsInfo2
                {
                    SType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_REQUIREMENTS_INFO_2,
                    Image = image
                };
                var req2 = new VkMemoryRequirements2
                {
                    SType = VK_STRUCTURE_TYPE_MEMORY_REQUIREMENTS_2,
                    PNext = &dedicatedReq
                };
                ctx.Api.GetImageMemoryRequirements2(ctx.Device, &reqInfo, &req2);
                memReq = req2.MemoryRequirements;
                if (dedicatedReq.RequiresDedicatedAllocation != 0 || dedicatedReq.PrefersDedicatedAllocation != 0)
                {
                    useDedicated = true;
                }
            }
            else
            {
                ctx.Api.GetImageMemoryRequirements(ctx.Device, image, &memReq);
            }

            var dedicatedAlloc = new VkMemoryDedicatedAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO,
                Image = image,
                Buffer = 0UL
            };
            var exportAlloc = new VkExportMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_EXPORT_MEMORY_ALLOCATE_INFO,
                PNext = useDedicated ? &dedicatedAlloc : null,
                HandleTypes = vkHandleBit
            };
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                PNext = &exportAlloc,
                AllocationSize = memReq.Size,
                MemoryTypeIndex = ctx.FindMemoryType(memReq.MemoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)
            };

            CheckResult(ctx.Api.AllocateMemory(ctx.Device, &allocInfo, null, &memory), "vkAllocateMemory(ExportableImage)");
            CheckResult(ctx.Api.BindImageMemory(ctx.Device, image, memory, 0), "vkBindImageMemory(ExportableImage)");

            ulong memoryOffset = 0UL;
            uint rowPitchBytes = checked((uint)(width * 4));
            if (linearTiling && ctx.Api.GetImageSubresourceLayout != null)
            {
                var subres = new VkImageSubresource
                {
                    AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = 0,
                    ArrayLayer = 0
                };
                VkSubresourceLayout layout = default;
                ctx.Api.GetImageSubresourceLayout(ctx.Device, image, &subres, &layout);
                memoryOffset = layout.Offset;
                if (layout.RowPitch > 0 && layout.RowPitch <= uint.MaxValue)
                {
                    rowPitchBytes = (uint)layout.RowPitch;
                }
            }

            if (zc.SupportsExternalSemaphores && zc.VkSemaphoreHandleTypeBit != 0)
            {
                var exportSemInfo = new VkExportSemaphoreCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_EXPORT_SEMAPHORE_CREATE_INFO,
                    HandleTypes = zc.VkSemaphoreHandleTypeBit
                };
                var semCreateInfo = new VkSemaphoreCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO,
                    PNext = &exportSemInfo
                };
                CheckResult(ctx.Api.CreateSemaphore(ctx.Device, &semCreateInfo, null, &renderFinishedSem), "vkCreateSemaphore(ExportRenderFinished)");
                CheckResult(ctx.Api.CreateSemaphore(ctx.Device, &semCreateInfo, null, &presentCompleteSem), "vkCreateSemaphore(ExportPresentComplete)");
            }

            return new VulkanExportedImageResource(
                image: image,
                memory: memory,
                allocationSize: memReq.Size,
                memoryOffset: memoryOffset,
                rowPitchBytes: rowPitchBytes,
                width: width,
                height: height,
                format: format,
                handleType: handleType,
                vkMemoryHandleTypeBit: vkHandleBit,
                dedicatedAllocation: useDedicated,
                linearTiling: linearTiling,
                renderFinishedSemaphore: renderFinishedSem,
                presentCompleteSemaphore: presentCompleteSem,
                vkSemaphoreHandleTypeBit: zc.VkSemaphoreHandleTypeBit);
        }
        catch
        {
            if (presentCompleteSem != 0) ctx.Api.DestroySemaphore(ctx.Device, presentCompleteSem, null);
            if (renderFinishedSem != 0) ctx.Api.DestroySemaphore(ctx.Device, renderFinishedSem, null);
            if (image != 0) ctx.Api.DestroyImage(ctx.Device, image, null);
            if (memory != 0) ctx.Api.FreeMemory(ctx.Device, memory, null);
            throw;
        }
    }
}

internal sealed class VulkanZeroCopyPresentRing : IDisposable
{
    internal const int DefaultSlotCount = 3;

    private sealed class RetiredSlotEntry(
        GpuTextureHandle texture,
        long generationId,
        long frameSequence,
        bool isZeroCopyMode)
    {
        public GpuTextureHandle Texture { get; } = texture;
        public long GenerationId { get; } = generationId;
        public long FrameSequence { get; set; } = frameSequence;
        public bool IsZeroCopyMode { get; } = isZeroCopyMode;
    }

    private readonly VulkanPreviewDevice _device;
    private readonly int _slotCount;
    private readonly GpuTextureHandle[] _slots;
    private readonly long[] _pendingFrames;
    private readonly List<RetiredSlotEntry> _retiredSlots = new();
    private readonly byte[]?[] _fallbackBuffers;
    private int _width;
    private int _height;
    private PreviewTextureFormat _format = PreviewTextureFormat.Rgba8Unorm;
    private bool _isZeroCopyMode;
    private bool _consumerSupportsExternalSemaphores = true;
    private string? _fallbackReason;
    private int _nextSlotIndex;
    private long _zeroCopyFrames;
    private long _fallbackFrames;
    private long _totalGpuToCpuBytes;
    private long _resizeCount;
    private long _ringBufferAllocations;
    private long _frameSequence;
    private bool _disposed;

    internal VulkanZeroCopyPresentRing(VulkanPreviewDevice device, int slotCount = DefaultSlotCount)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (slotCount < 1 || slotCount > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(slotCount), slotCount, "Slot count must be between 1 and 4.");
        }
        _device = device;
        _slotCount = slotCount;
        _slots = new GpuTextureHandle[slotCount];
        _pendingFrames = new long[slotCount];
        _fallbackBuffers = new byte[slotCount][];
    }

    internal int Width => _width;
    internal int Height => _height;
    internal int SlotCount => _slotCount;
    internal int RetiredSlotCount => _retiredSlots.Count;
    internal int PendingFrameCount => CountPendingFrames();
    internal bool IsZeroCopyActive => _isZeroCopyMode;
    internal bool UsesExternalSemaphores =>
        _isZeroCopyMode && _device.Capabilities.SupportsZeroCopyExternalSemaphores && _consumerSupportsExternalSemaphores;
    internal string? FallbackReason => _fallbackReason;

    private int CountPendingFrames()
    {
        int pending = 0;
        for (int i = 0; i < _pendingFrames.Length; i++)
        {
            if (_pendingFrames[i] != 0)
            {
                pending++;
            }
        }
        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            if (_retiredSlots[i].FrameSequence != 0)
            {
                pending++;
            }
        }
        return pending;
    }

    internal void SetConsumerExternalSemaphoreSupport(bool supported)
    {
        _consumerSupportsExternalSemaphores = supported;
        if (!supported)
        {
            DisableExternalSemaphoresOnAllSlots();
        }
    }

    internal VulkanZeroCopyTelemetry CaptureTelemetry() => new(
        IsZeroCopyActive: _isZeroCopyMode,
        HandleType: _isZeroCopyMode ? _device.Capabilities.ZeroCopyHandleType : PreviewZeroCopyHandleType.None,
        UsesExternalSemaphores: UsesExternalSemaphores,
        FallbackReason: _fallbackReason,
        ZeroCopyFramesPresented: Volatile.Read(ref _zeroCopyFrames),
        FallbackReadbackFramesPresented: Volatile.Read(ref _fallbackFrames),
        TotalGpuToCpuBytesCopied: Volatile.Read(ref _totalGpuToCpuBytes),
        ResizeReallocations: Volatile.Read(ref _resizeCount),
        RingBufferAllocations: Volatile.Read(ref _ringBufferAllocations),
        Handles: VulkanZeroCopyHandleTracker.CaptureSnapshot());

    internal void EnsureSize(
        int width,
        int height,
        PreviewTextureFormat format = PreviewTextureFormat.Rgba8Unorm,
        bool forceFallbackReadback = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Present ring dimensions must be positive.");
        }

        bool wantZeroCopy = !forceFallbackReadback;
        if (wantZeroCopy && !_device.Capabilities.SupportsZeroCopyPresentation)
            throw new PlatformNotSupportedException(_device.ZeroCopyCapabilities.UnavailableReason);

        if (_width == width && _height == height && _format == format && _isZeroCopyMode == wantZeroCopy)
        {
            return;
        }

        if (CountPendingFrames() >= _slotCount)
            throw new VulkanPresentBusyException();
        RetireActiveSlotsForResize();
        _resizeCount++;

        Array.Clear(_fallbackBuffers);
        _width = width;
        _height = height;
        _format = format;
        _isZeroCopyMode = wantZeroCopy;
        _fallbackReason = wantZeroCopy ? null : "CPU readback requested.";
        _nextSlotIndex = 0;
    }

    internal GpuTextureHandle AcquireNextWriteSlot(out int slotIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_width <= 0 || _height <= 0)
        {
            throw new InvalidOperationException("Call EnsureSize before acquiring a Vulkan present slot.");
        }
        if (CountPendingFrames() >= _slotCount)
        {
            throw new VulkanPresentBusyException();
        }

        for (int i = 0; i < _slotCount; i++)
        {
            slotIndex = (_nextSlotIndex + i) % _slotCount;
            if (_pendingFrames[slotIndex] != 0) continue;
            ref var handle = ref _slots[slotIndex];
            if (!handle.IsValid)
            {
                handle = _device.CreateTexture(new PreviewTextureDesc(
                    Width: _width,
                    Height: _height,
                    Format: _format,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource |
                           PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                    SharedKeyedMutex: _isZeroCopyMode));
                if (_isZeroCopyMode && !_consumerSupportsExternalSemaphores)
                    _device.SetSharedTextureExternalSemaphoreSync(handle, enabled: false);
            }
            if (!_isZeroCopyMode || _device.AcquireSharedTexture(handle, timeoutMs: 0))
                return handle;
        }
        throw new VulkanPresentBusyException();
    }

    private bool IsPending(in VulkanZeroCopyFramePacket packet) =>
        !_disposed && _isZeroCopyMode && packet.IsZeroCopy &&
        (uint)packet.SlotIndex < (uint)_slotCount && packet.FrameSequence != 0 &&
        _pendingFrames[packet.SlotIndex] == packet.FrameSequence &&
        _slots[packet.SlotIndex] == packet.VulkanTexture && packet.GenerationId != 0 &&
        _device.GetZeroCopyGenerationId(packet.VulkanTexture) == packet.GenerationId;

    private bool TryFindRetiredPendingIndex(in VulkanZeroCopyFramePacket packet, out int retiredIndex)
    {
        retiredIndex = -1;
        if (_disposed || !packet.IsZeroCopy || packet.FrameSequence == 0 || packet.GenerationId == 0 || _retiredSlots.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            var entry = _retiredSlots[i];
            if (entry.IsZeroCopyMode
                && entry.FrameSequence == packet.FrameSequence
                && entry.Texture == packet.VulkanTexture
                && entry.GenerationId == packet.GenerationId)
            {
                retiredIndex = i;
                return true;
            }
        }
        return false;
    }

    internal bool TryExportSlot(in VulkanZeroCopyFramePacket packet, out PreviewZeroCopyExportInfo exportInfo)
    {
        exportInfo = default;
        if (IsPending(packet))
        {
            return _device.TryExportTextureZeroCopy(packet.VulkanTexture, out exportInfo);
        }
        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            return _device.TryExportTextureZeroCopy(_retiredSlots[retiredIdx].Texture, out exportInfo);
        }
        return false;
    }

    internal VulkanZeroCopyFramePacket EndFrameAndBuildPacket(int slotIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)slotIndex >= (uint)_slotCount || !_slots[slotIndex].IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex));
        }

        GpuTextureHandle tex = _slots[slotIndex];
        if (_isZeroCopyMode)
        {
            if (_pendingFrames[slotIndex] != 0) throw new VulkanPresentBusyException();
            if (!_consumerSupportsExternalSemaphores)
            {
                _device.SetSharedTextureExternalSemaphoreSync(tex, enabled: false);
            }
            bool usedExternalSemaphores = _device.SubmitSharedTextureForPresent(tex);
            long genId = _device.GetZeroCopyGenerationId(tex);
            long sequence = Interlocked.Increment(ref _frameSequence);
            _pendingFrames[slotIndex] = sequence;
            _nextSlotIndex = (slotIndex + 1) % _slotCount;
            Interlocked.Increment(ref _zeroCopyFrames);
            return new VulkanZeroCopyFramePacket(
                GenerationId: genId,
                SlotIndex: slotIndex,
                Width: _width,
                Height: _height,
                Format: _format,
                IsZeroCopy: true,
                UsesExternalSemaphores: usedExternalSemaphores,
                VulkanTexture: tex,
                FallbackRgbaPixels: null,
                FallbackReason: null,
                GpuToCpuBytesCopiedThisFrame: 0L,
                FrameSequence: sequence);
        }

        if (_fallbackBuffers[slotIndex] == null)
        {
            _fallbackBuffers[slotIndex] = new byte[checked(_width * _height * 4)];
            _ringBufferAllocations++;
        }
        byte[] buffer = _fallbackBuffers[slotIndex]!;
        _device.ReadPixelsInto(tex, _width, _height, _format, buffer);
        _nextSlotIndex = (slotIndex + 1) % _slotCount;
        long bytesCopied = buffer.Length;
        Interlocked.Increment(ref _fallbackFrames);
        Interlocked.Add(ref _totalGpuToCpuBytes, bytesCopied);

        return new VulkanZeroCopyFramePacket(
            GenerationId: 0L,
            SlotIndex: slotIndex,
            Width: _width,
            Height: _height,
            Format: _format,
            IsZeroCopy: false,
            UsesExternalSemaphores: false,
            VulkanTexture: tex,
            FallbackRgbaPixels: buffer,
            FallbackReason: _fallbackReason,
            GpuToCpuBytesCopiedThisFrame: bytesCopied,
            FrameSequence: Interlocked.Increment(ref _frameSequence));
    }

    internal bool FlushSlotForNonSemaphoreConsumer(in VulkanZeroCopyFramePacket packet)
    {
        if (IsPending(packet))
        {
            _device.FlushSharedTextureForFenceConsumer(packet.VulkanTexture);
            _consumerSupportsExternalSemaphores = false;
            DisableExternalSemaphoresOnAllSlots();
            return true;
        }
        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            _device.FlushSharedTextureForFenceConsumer(_retiredSlots[retiredIdx].Texture);
            _consumerSupportsExternalSemaphores = false;
            DisableExternalSemaphoresOnAllSlots();
            return true;
        }
        return false;
    }

    internal bool NotifyConsumerCompleted(in VulkanZeroCopyFramePacket packet, bool consumerSignaledExternalSemaphore)
    {
        if (IsPending(packet))
        {
            if (consumerSignaledExternalSemaphore != (packet.UsesExternalSemaphores && _consumerSupportsExternalSemaphores))
                throw new InvalidOperationException("The viewport did not use the agreed Vulkan synchronization mode.");
            _device.CompleteSharedTexturePresent(packet.VulkanTexture, consumerSignaledExternalSemaphore);
            _pendingFrames[packet.SlotIndex] = 0;
            return true;
        }

        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            var entry = _retiredSlots[retiredIdx];
            if (consumerSignaledExternalSemaphore != (packet.UsesExternalSemaphores && _consumerSupportsExternalSemaphores))
                throw new InvalidOperationException("The viewport did not use the agreed Vulkan synchronization mode.");
            _device.CompleteSharedTexturePresent(entry.Texture, consumerSignaledExternalSemaphore);
            entry.FrameSequence = 0;
            _retiredSlots.RemoveAt(retiredIdx);
            bool waited = entry.IsZeroCopyMode && _device.WaitForSharedTextureConsumerIfNeeded(entry.Texture);
            _device.DestroyExportedTextureDeferred(entry.Texture, waited);
            return true;
        }

        return false;
    }

    internal bool DiscardFrame(in VulkanZeroCopyFramePacket packet)
    {
        if (IsPending(packet))
        {
            _device.DiscardSharedTexturePresentation(packet.VulkanTexture);
            _pendingFrames[packet.SlotIndex] = 0;
            return true;
        }

        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            var entry = _retiredSlots[retiredIdx];
            bool waited = entry.IsZeroCopyMode && _device.DiscardSharedTexturePresentationAndCheckWait(entry.Texture);
            entry.FrameSequence = 0;
            _retiredSlots.RemoveAt(retiredIdx);
            _device.DestroyExportedTextureDeferred(entry.Texture, waited);
            return true;
        }

        return false;
    }

    private void DisableExternalSemaphoresOnAllSlots()
    {
        for (int i = 0; i < _slotCount; i++)
        {
            if (_slots[i].IsValid)
            {
                _device.SetSharedTextureExternalSemaphoreSync(_slots[i], enabled: false);
            }
        }
        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            if (_retiredSlots[i].Texture.IsValid)
            {
                _device.SetSharedTextureExternalSemaphoreSync(_retiredSlots[i].Texture, enabled: false);
            }
        }
    }

    internal GpuTextureHandle GetSlotTexture(int slotIndex) => _slots[slotIndex];

    private void RetireActiveSlotsForResize()
    {
        for (int i = 0; i < _slotCount; i++)
        {
            var tex = _slots[i];
            long pendingSeq = _pendingFrames[i];
            _slots[i] = default;
            _pendingFrames[i] = 0;
            if (!tex.IsValid)
            {
                continue;
            }

            if (pendingSeq != 0 && _isZeroCopyMode)
            {
                _retiredSlots.Add(new RetiredSlotEntry(
                    tex,
                    _device.GetZeroCopyGenerationId(tex),
                    pendingSeq,
                    _isZeroCopyMode));
            }
            else
            {
                bool waited = _isZeroCopyMode && _device.WaitForSharedTextureConsumerIfNeeded(tex);
                _device.DestroyExportedTextureDeferred(tex, waited);
            }
        }
        _width = 0;
        _height = 0;
    }

    private void ReleaseAllSlotsOnDispose()
    {
        bool destroyedAnyExported = false;
        for (int i = 0; i < _slotCount; i++)
        {
            var tex = _slots[i];
            long pendingSeq = _pendingFrames[i];
            _slots[i] = default;
            _pendingFrames[i] = 0;
            if (!tex.IsValid)
            {
                continue;
            }

            bool waited = false;
            if (_isZeroCopyMode)
            {
                if (pendingSeq != 0)
                {
                    waited |= _device.DiscardSharedTexturePresentationAndCheckWait(tex);
                }
                waited |= _device.WaitForSharedTextureConsumerIfNeeded(tex);
                destroyedAnyExported = true;
            }
            _device.DestroyExportedTextureDeferred(tex, waited);
        }

        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            var entry = _retiredSlots[i];
            if (!entry.Texture.IsValid)
            {
                continue;
            }

            bool waited = false;
            if (entry.IsZeroCopyMode)
            {
                if (entry.FrameSequence != 0)
                {
                    waited |= _device.DiscardSharedTexturePresentationAndCheckWait(entry.Texture);
                }
                waited |= _device.WaitForSharedTextureConsumerIfNeeded(entry.Texture);
                destroyedAnyExported = true;
            }
            _device.DestroyExportedTextureDeferred(entry.Texture, waited);
        }
        _retiredSlots.Clear();
        _width = 0;
        _height = 0;

        if (destroyedAnyExported)
        {
            _device.Flush();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReleaseAllSlotsOnDispose();
        Array.Clear(_fallbackBuffers);
    }
}
