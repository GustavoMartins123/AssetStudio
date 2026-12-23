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
            uint memoryTypeIndex = ctx.FindMemoryType(memReq.MemoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
            var allocInfo = new VkMemoryAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO,
                PNext = &exportAlloc,
                AllocationSize = memReq.Size,
                MemoryTypeIndex = memoryTypeIndex
            };

            _ = ctx.MemoryAllocator.AllocateRawMemoryWithRecovery(&allocInfo, memReq.Size, out memory);
            ctx.MemoryAllocator.RegisterExternalAllocation(memory, memReq.Size, memoryTypeIndex);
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
                memoryTypeIndex: memoryTypeIndex,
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
            if (memory != 0)
            {
                ctx.MemoryAllocator.UnregisterExternalAllocation(memory);
                ctx.Api.FreeMemory(ctx.Device, memory, null);
            }
            throw;
        }
    }
}
