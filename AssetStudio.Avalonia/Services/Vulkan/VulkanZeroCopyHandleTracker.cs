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

        if (closed)
        {
            Interlocked.Increment(ref _totalClosed);
            Interlocked.Decrement(ref _activeUnclosed);
        }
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
