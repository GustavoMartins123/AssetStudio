#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.OpenGl;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed record VulkanGlImportedSurface(
    long GenerationId,
    PreviewZeroCopyHandleType HandleType,
    uint GlTexture,
    uint GlMemoryObject,
    uint GlReadySemaphore,
    uint GlCompleteSemaphore,
    nint EglImage,
    int Width,
    int Height,
    PreviewTextureFormat Format)
{
    internal bool HasExternalSemaphores => GlReadySemaphore != 0 && GlCompleteSemaphore != 0;
}

/// <summary>
/// Pure OpenGL / EGL zero-copy texture consumer for exported Vulkan external memory &amp; semaphores.
/// Supports:
/// <list type="bullet">
///   <item>Windows WGL/OpenGL: <c>GL_EXT_memory_object</c> + <c>GL_EXT_memory_object_win32</c> + <c>GL_EXT_semaphore</c> + <c>GL_EXT_semaphore_win32</c>.</item>
///   <item>Linux EGL/GLX/OpenGL: <c>GL_EXT_memory_object</c> + <c>GL_EXT_memory_object_fd</c> + <c>GL_EXT_semaphore</c> + <c>GL_EXT_semaphore_fd</c>.</item>
///   <item>Linux EGL DMA-BUF fallback: <c>EGL_KHR_image_base</c> + <c>EGL_EXT_image_dma_buf_import</c> + <c>GL_OES_EGL_image</c>.</item>
/// </list>
/// Contains zero Avalonia UI or OpenTK imports so pure-service architecture tests remain clean.
/// </summary>
internal sealed unsafe class VulkanGlZeroCopyInterop : IDisposable
{
    private const uint GL_NO_ERROR = 0;
    private const uint GL_EXTENSIONS = 0x1F03;
    private const uint GL_NUM_EXTENSIONS = 0x821D;
    private const uint GL_RENDERER = 0x1F01;
    private const uint GL_TEXTURE_2D = 0x0DE1;
    private const uint GL_RGBA8 = 0x8058;
    private const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    private const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    private const uint GL_TEXTURE_WRAP_S = 0x2802;
    private const uint GL_TEXTURE_WRAP_T = 0x2803;
    private const uint GL_TEXTURE_BASE_LEVEL = 0x813C;
    private const uint GL_TEXTURE_MAX_LEVEL = 0x813D;
    private const int GL_NEAREST = 0x2600;
    private const int GL_LINEAR = 0x2601;
    private const int GL_CLAMP_TO_EDGE = 0x812F;
    private const uint GL_TEXTURE_SWIZZLE_R = 0x8E42;
    private const uint GL_TEXTURE_SWIZZLE_B = 0x8E44;
    private const int GL_RED = 0x1903;
    private const int GL_BLUE = 0x1905;

    // GL_EXT_memory_object / GL_EXT_memory_object_fd / GL_EXT_memory_object_win32
    private const uint GL_TEXTURE_TILING_EXT = 0x9580;
    private const uint GL_DEDICATED_MEMORY_OBJECT_EXT = 0x9581;
    private const int GL_OPTIMAL_TILING_EXT = 0x9584;
    private const int GL_LINEAR_TILING_EXT = 0x9585;
    private const uint GL_HANDLE_TYPE_OPAQUE_FD_EXT = 0x9586;
    private const uint GL_HANDLE_TYPE_OPAQUE_WIN32_EXT = 0x9587;
    private const uint GL_NUM_DEVICE_UUIDS_EXT = 0x9596;
    private const uint GL_DEVICE_UUID_EXT = 0x9597;
    private const uint GL_DRIVER_UUID_EXT = 0x9598;
    private const uint GL_DEVICE_LUID_EXT = 0x9599;

    // GL_EXT_semaphore layouts
    private const uint GL_LAYOUT_GENERAL_EXT = 0x958D;
    private const uint GL_LAYOUT_COLOR_ATTACHMENT_EXT = 0x958E;
    private const uint GL_LAYOUT_SHADER_READ_ONLY_EXT = 0x9591;

    private const uint GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    private const uint GL_SYNC_FLUSH_COMMANDS_BIT = 0x00000001;
    private const uint GL_ALREADY_SIGNALED = 0x911A;
    private const uint GL_TIMEOUT_EXPIRED = 0x911B;
    private const uint GL_CONDITION_SATISFIED = 0x911C;

    // EGL DMA-BUF import constants
    private const int EGL_NONE = 0x3038;
    private const int EGL_EXTENSIONS = 0x3055;
    private const int EGL_HEIGHT = 0x3056;
    private const int EGL_WIDTH = 0x3057;
    private const uint EGL_LINUX_DMA_BUF_EXT = 0x3270;
    private const int EGL_LINUX_DRM_FOURCC_EXT = 0x3271;
    private const int EGL_DMA_BUF_PLANE0_FD_EXT = 0x3272;
    private const int EGL_DMA_BUF_PLANE0_OFFSET_EXT = 0x3273;
    private const int EGL_DMA_BUF_PLANE0_PITCH_EXT = 0x3274;
    private const int EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT = 0x3443;
    private const int EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT = 0x3444;
    private const int DRM_FORMAT_ABGR8888 = 0x34324241; // R8G8B8A8 in little-endian memory
    private const int DRM_FORMAT_ARGB8888 = 0x34325241; // B8G8R8A8 in little-endian memory

    private readonly Dictionary<long, VulkanGlImportedSurface> _surfaces = new();
    private readonly nint _eglDisplay;
    private readonly byte[][] _deviceUuids;
    private readonly byte[] _driverUuid;
    private readonly long _deviceLuid;
    private readonly bool _hasDeviceLuid;
    private readonly bool _isSoftwareRenderer;

    // Core GL entry points
    private readonly delegate* unmanaged<uint> _glGetError;
    private readonly delegate* unmanaged<int, uint*, void> _glGenTextures;
    private readonly delegate* unmanaged<int, uint*, void> _glDeleteTextures;
    private readonly delegate* unmanaged<uint, uint, void> _glBindTexture;
    private readonly delegate* unmanaged<uint, uint, int, void> _glTexParameteri;
    private readonly delegate* unmanaged<void> _glFlush;
    private readonly delegate* unmanaged<void> _glFinish;
    private readonly delegate* unmanaged<uint, uint, nint> _glFenceSync;
    private readonly delegate* unmanaged<nint, uint, ulong, uint> _glClientWaitSync;
    private readonly delegate* unmanaged<nint, void> _glDeleteSync;

    // GL_EXT_memory_object entry points
    private readonly delegate* unmanaged<int, uint*, void> _glCreateMemoryObjectsEXT;
    private readonly delegate* unmanaged<int, uint*, void> _glDeleteMemoryObjectsEXT;
    private readonly delegate* unmanaged<uint, uint, int*, void> _glMemoryObjectParameterivEXT;
    private readonly delegate* unmanaged<uint, ulong, uint, int, void> _glImportMemoryFdEXT;
    private readonly delegate* unmanaged<uint, ulong, uint, nint, void> _glImportMemoryWin32HandleEXT;
    private readonly delegate* unmanaged<uint, int, uint, int, int, uint, ulong, void> _glTexStorageMem2DEXT;

    // GL_EXT_semaphore entry points
    private readonly delegate* unmanaged<int, uint*, void> _glGenSemaphoresEXT;
    private readonly delegate* unmanaged<int, uint*, void> _glDeleteSemaphoresEXT;
    private readonly delegate* unmanaged<uint, uint, int, void> _glImportSemaphoreFdEXT;
    private readonly delegate* unmanaged<uint, uint, nint, void> _glImportSemaphoreWin32HandleEXT;
    private readonly delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void> _glWaitSemaphoreEXT;
    private readonly delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void> _glSignalSemaphoreEXT;

    // EGL DMA-BUF entry points (Linux)
    private readonly delegate* unmanaged<nint, nint, uint, nint, int*, nint> _eglCreateImageKHR;
    private readonly delegate* unmanaged<nint, nint, int> _eglDestroyImageKHR;
    private readonly delegate* unmanaged<uint, nint, void> _glEGLImageTargetTexture2DOES;

    private bool _disposed;

    internal bool IsAvailable { get; }
    internal bool SupportsMemoryObjectFd { get; }
    internal bool SupportsMemoryObjectWin32 { get; }
    internal bool SupportsSemaphoreFd { get; }
    internal bool SupportsSemaphoreWin32 { get; }
    internal bool SupportsExternalSemaphores => SupportsSemaphoreWin32 || SupportsSemaphoreFd;
    internal bool SupportsEglDmaBufImport { get; }
    internal bool SupportsEglDmaBufModifiers { get; }
    internal string? UnavailableReason { get; }
    internal string RendererName { get; } = string.Empty;
    internal uint LastGlError { get; private set; }
    internal int ImportedSurfaceCount => _surfaces.Count;
    internal bool HasDeviceLuid => _hasDeviceLuid;
    internal long DeviceLuid => _deviceLuid;

    internal VulkanGlZeroCopyInterop(Func<string, nint> getProcAddress, nint eglDisplay = 0, bool disableExternalSemaphores = false)
    {
        ArgumentNullException.ThrowIfNull(getProcAddress);

        _deviceUuids = Array.Empty<byte[]>();
        _driverUuid = Array.Empty<byte>();
        _eglDisplay = eglDisplay;

        _glGetError = (delegate* unmanaged<uint>)getProcAddress("glGetError");
        var glGetString = (delegate* unmanaged<uint, byte*>)getProcAddress("glGetString");
        var glGetStringi = (delegate* unmanaged<uint, uint, byte*>)getProcAddress("glGetStringi");
        var glGetIntegerv = (delegate* unmanaged<uint, int*, void>)getProcAddress("glGetIntegerv");
        _glGenTextures = (delegate* unmanaged<int, uint*, void>)getProcAddress("glGenTextures");
        _glDeleteTextures = (delegate* unmanaged<int, uint*, void>)getProcAddress("glDeleteTextures");
        _glBindTexture = (delegate* unmanaged<uint, uint, void>)getProcAddress("glBindTexture");
        _glTexParameteri = (delegate* unmanaged<uint, uint, int, void>)getProcAddress("glTexParameteri");
        _glFlush = (delegate* unmanaged<void>)getProcAddress("glFlush");
        _glFinish = (delegate* unmanaged<void>)getProcAddress("glFinish");
        _glFenceSync = (delegate* unmanaged<uint, uint, nint>)getProcAddress("glFenceSync");
        _glClientWaitSync = (delegate* unmanaged<nint, uint, ulong, uint>)getProcAddress("glClientWaitSync");
        _glDeleteSync = (delegate* unmanaged<nint, void>)getProcAddress("glDeleteSync");

        if (_glGetError == null || glGetString == null || glGetIntegerv == null ||
            _glGenTextures == null || _glDeleteTextures == null || _glBindTexture == null ||
            _glTexParameteri == null || _glFlush == null)
        {
            UnavailableReason = "No active OpenGL context or required core GL entry points are missing.";
            return;
        }

        DrainErrors();
        RendererName = ReadUtf8(glGetString(GL_RENDERER));
        if (string.IsNullOrEmpty(RendererName))
        {
            UnavailableReason = "No active OpenGL context on current thread (glGetString(GL_RENDERER) returned null).";
            return;
        }

        _isSoftwareRenderer = RendererName.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
            || RendererName.Contains("softpipe", StringComparison.OrdinalIgnoreCase)
            || RendererName.Contains("swrast", StringComparison.OrdinalIgnoreCase)
            || RendererName.Contains("Software Renderer", StringComparison.OrdinalIgnoreCase);

        var extensions = QueryGlExtensions(glGetString, glGetStringi, glGetIntegerv);

        bool hasMemObjExt = extensions.Contains("GL_EXT_memory_object");
        bool hasMemObjFdExt = hasMemObjExt && extensions.Contains("GL_EXT_memory_object_fd");
        bool hasMemObjWin32Ext = hasMemObjExt && extensions.Contains("GL_EXT_memory_object_win32");
        bool hasSemExt = extensions.Contains("GL_EXT_semaphore");
        bool hasSemFdExt = hasSemExt && extensions.Contains("GL_EXT_semaphore_fd");
        bool hasSemWin32Ext = hasSemExt && extensions.Contains("GL_EXT_semaphore_win32");

        if (hasMemObjExt)
        {
            _glCreateMemoryObjectsEXT = (delegate* unmanaged<int, uint*, void>)getProcAddress("glCreateMemoryObjectsEXT");
            _glDeleteMemoryObjectsEXT = (delegate* unmanaged<int, uint*, void>)getProcAddress("glDeleteMemoryObjectsEXT");
            _glMemoryObjectParameterivEXT = (delegate* unmanaged<uint, uint, int*, void>)getProcAddress("glMemoryObjectParameterivEXT");
            _glTexStorageMem2DEXT = (delegate* unmanaged<uint, int, uint, int, int, uint, ulong, void>)getProcAddress("glTexStorageMem2DEXT");
            if (hasMemObjFdExt)
            {
                _glImportMemoryFdEXT = (delegate* unmanaged<uint, ulong, uint, int, void>)getProcAddress("glImportMemoryFdEXT");
            }
            if (hasMemObjWin32Ext)
            {
                _glImportMemoryWin32HandleEXT = (delegate* unmanaged<uint, ulong, uint, nint, void>)getProcAddress("glImportMemoryWin32HandleEXT");
            }

            QueryDeviceIdentity(getProcAddress, glGetIntegerv, out _deviceUuids, out _driverUuid, out _deviceLuid, out _hasDeviceLuid);
        }

        if (hasSemExt && !disableExternalSemaphores)
        {
            _glGenSemaphoresEXT = (delegate* unmanaged<int, uint*, void>)getProcAddress("glGenSemaphoresEXT");
            _glDeleteSemaphoresEXT = (delegate* unmanaged<int, uint*, void>)getProcAddress("glDeleteSemaphoresEXT");
            _glWaitSemaphoreEXT = (delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void>)getProcAddress("glWaitSemaphoreEXT");
            _glSignalSemaphoreEXT = (delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void>)getProcAddress("glSignalSemaphoreEXT");
            if (hasSemFdExt)
            {
                _glImportSemaphoreFdEXT = (delegate* unmanaged<uint, uint, int, void>)getProcAddress("glImportSemaphoreFdEXT");
            }
            if (hasSemWin32Ext)
            {
                _glImportSemaphoreWin32HandleEXT = (delegate* unmanaged<uint, uint, nint, void>)getProcAddress("glImportSemaphoreWin32HandleEXT");
            }
        }

        bool baseMemObjReady = _glCreateMemoryObjectsEXT != null && _glDeleteMemoryObjectsEXT != null && _glTexStorageMem2DEXT != null;
        SupportsMemoryObjectFd = OperatingSystem.IsLinux() && baseMemObjReady && _glImportMemoryFdEXT != null;
        SupportsMemoryObjectWin32 = OperatingSystem.IsWindows() && baseMemObjReady && _glImportMemoryWin32HandleEXT != null;

        bool baseSemReady = !disableExternalSemaphores && _glGenSemaphoresEXT != null && _glDeleteSemaphoresEXT != null &&
            _glWaitSemaphoreEXT != null && _glSignalSemaphoreEXT != null;
        SupportsSemaphoreFd = SupportsMemoryObjectFd && baseSemReady && _glImportSemaphoreFdEXT != null;
        SupportsSemaphoreWin32 = SupportsMemoryObjectWin32 && baseSemReady && _glImportSemaphoreWin32HandleEXT != null;

        // Linux EGL DMA-BUF import probing
        if (OperatingSystem.IsLinux() && (extensions.Contains("GL_OES_EGL_image") || extensions.Contains("GL_EXT_EGL_image_storage")))
        {
            nint resolvedDisplay = _eglDisplay;
            if (resolvedDisplay == 0)
            {
                var getCurrDpy = (delegate* unmanaged<nint>)getProcAddress("eglGetCurrentDisplay");
                if (getCurrDpy != null)
                {
                    resolvedDisplay = getCurrDpy();
                }
            }
            if (resolvedDisplay != 0)
            {
                var eglQueryStr = (delegate* unmanaged<nint, int, byte*>)getProcAddress("eglQueryString");
                string eglExts = eglQueryStr != null ? ReadUtf8(eglQueryStr(resolvedDisplay, EGL_EXTENSIONS)) : string.Empty;
                if (HasExtension(eglExts, "EGL_KHR_image_base") && HasExtension(eglExts, "EGL_EXT_image_dma_buf_import"))
                {
                    _eglCreateImageKHR = (delegate* unmanaged<nint, nint, uint, nint, int*, nint>)getProcAddress("eglCreateImageKHR");
                    _eglDestroyImageKHR = (delegate* unmanaged<nint, nint, int>)getProcAddress("eglDestroyImageKHR");
                    _glEGLImageTargetTexture2DOES = (delegate* unmanaged<uint, nint, void>)getProcAddress("glEGLImageTargetTexture2DOES");
                    if (_eglCreateImageKHR != null && _eglDestroyImageKHR != null && _glEGLImageTargetTexture2DOES != null)
                    {
                        _eglDisplay = resolvedDisplay;
                        SupportsEglDmaBufImport = true;
                        SupportsEglDmaBufModifiers = HasExtension(eglExts, "EGL_EXT_image_dma_buf_import_modifiers");
                    }
                }
            }
        }

        IsAvailable = SupportsMemoryObjectWin32 || SupportsMemoryObjectFd || SupportsEglDmaBufImport;
        if (!IsAvailable)
        {
            UnavailableReason = OperatingSystem.IsWindows()
                ? $"OpenGL context '{RendererName}' does not expose GL_EXT_memory_object + GL_EXT_memory_object_win32."
                : OperatingSystem.IsLinux()
                    ? $"OpenGL context '{RendererName}' does not expose GL_EXT_memory_object_fd or EGL_EXT_image_dma_buf_import."
                    : $"Vulkan->OpenGL external memory interop is unsupported on this OS ({RendererName}).";
        }
        DrainErrors();
    }

    internal static bool TryCreate(
        Func<string, nint> getProcAddress,
        out VulkanGlZeroCopyInterop? interop,
        nint eglDisplay = 0,
        bool disableExternalSemaphores = false)
    {
        var candidate = new VulkanGlZeroCopyInterop(getProcAddress, eglDisplay, disableExternalSemaphores);
        if (candidate.IsAvailable)
        {
            interop = candidate;
            return true;
        }
        candidate.Dispose();
        interop = null;
        return false;
    }

    /// <summary>
    /// Checks whether the Vulkan physical device is compatible with this OpenGL context for
    /// opaque external memory import (UUID/LUID verification when both drivers expose hardware IDs).
    /// </summary>
    internal bool IsCompatibleWithVulkanDevice(VulkanZeroCopyCapabilities vkCaps, out string? mismatchReason)
    {
        mismatchReason = null;
        if (!IsAvailable || !vkCaps.IsSupported)
        {
            mismatchReason = UnavailableReason ?? vkCaps.UnavailableReason ?? "Zero-copy interop unavailable.";
            return false;
        }

        if (vkCaps.PrimaryHandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32 && !SupportsMemoryObjectWin32)
        {
            mismatchReason = "OpenGL context lacks GL_EXT_memory_object_win32 required for Vulkan OPAQUE_WIN32 import.";
            return false;
        }
        if (vkCaps.PrimaryHandleType == PreviewZeroCopyHandleType.VulkanOpaqueFd && !SupportsMemoryObjectFd)
        {
            if (!(vkCaps.SupportsDmaBufExport && SupportsEglDmaBufImport))
            {
                mismatchReason = "OpenGL context lacks GL_EXT_memory_object_fd (and DMA-BUF export/import is unavailable).";
                return false;
            }
        }
        if (vkCaps.PrimaryHandleType == PreviewZeroCopyHandleType.VulkanDmaBufFd && !SupportsEglDmaBufImport)
        {
            mismatchReason = "OpenGL context lacks EGL_EXT_image_dma_buf_import required for DMA-BUF import.";
            return false;
        }

        // Verify Windows LUID match when both drivers report valid LUIDs.
        if (OperatingSystem.IsWindows() && _hasDeviceLuid && vkCaps.DeviceLuidValid && _deviceLuid != 0 && vkCaps.DeviceLuid != 0)
        {
            if (_deviceLuid != vkCaps.DeviceLuid)
            {
                mismatchReason = $"Adapter LUID mismatch: OpenGL=0x{_deviceLuid:X16}, Vulkan=0x{vkCaps.DeviceLuid:X16}.";
                return false;
            }
            return true;
        }

        // Verify Device UUID match when both drivers report non-zero UUIDs (allow software Mesa pair when driver UUID matches or llvmpipe).
        if (vkCaps.DeviceUuid.Length == 16 && !IsAllZero(vkCaps.DeviceUuid) && _deviceUuids.Length > 0)
        {
            bool anyNonZeroGlUuid = false;
            for (int i = 0; i < _deviceUuids.Length; i++)
            {
                if (IsAllZero(_deviceUuids[i])) continue;
                anyNonZeroGlUuid = true;
                if (vkCaps.DeviceUuid.AsSpan().SequenceEqual(_deviceUuids[i]))
                {
                    return true;
                }
            }

            if (anyNonZeroGlUuid && !_isSoftwareRenderer)
            {
                mismatchReason = "OpenGL and Vulkan report different hardware device UUIDs.";
                return false;
            }
        }

        return true;
    }

    internal bool TryGetSurface(long generationId, out VulkanGlImportedSurface? surface) =>
        _surfaces.TryGetValue(generationId, out surface);

    /// <summary>
    /// Imports an exported Vulkan render target ONCE into the active OpenGL context and caches it
    /// under <see cref="PreviewZeroCopyExportInfo.GenerationId"/>.
    /// Deterministically closes or records ownership transfer for EVERY OS handle in <paramref name="exportInfo"/>,
    /// including on failure paths, guaranteeing zero handle leaks.
    /// </summary>
    internal bool TryImportSurface(ref PreviewZeroCopyExportInfo exportInfo, out VulkanGlImportedSurface? surface)
    {
        surface = null;
        if (!IsAvailable || _disposed || !exportInfo.IsValid)
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
            return false;
        }

        if (exportInfo.GenerationId != 0 && _surfaces.TryGetValue(exportInfo.GenerationId, out var existing))
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
            surface = existing;
            return true;
        }

        if (!TryMapGlInternalFormat(exportInfo.Format, out uint glInternalFormat))
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
            return false;
        }

        if (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanDmaBufFd)
        {
            return TryImportDmaBufSurface(ref exportInfo, out surface);
        }

        if (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32 && !SupportsMemoryObjectWin32)
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
            return false;
        }
        if (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueFd && !SupportsMemoryObjectFd)
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
            return false;
        }

        uint memObj = 0;
        uint tex = 0;
        uint readySem = 0;
        uint completeSem = 0;
        bool memTransferredToGl = false;
        bool readySemTransferredToGl = false;
        bool completeSemTransferredToGl = false;

        try
        {
            DrainErrors();

            _glCreateMemoryObjectsEXT(1, &memObj);
            if (memObj == 0)
            {
                LastGlError = _glGetError();
                return false;
            }

            if (exportInfo.DedicatedAllocation && _glMemoryObjectParameterivEXT != null)
            {
                int dedicated = 1;
                _glMemoryObjectParameterivEXT(memObj, GL_DEDICATED_MEMORY_OBJECT_EXT, &dedicated);
                // Ignore unsupported enum errors on implementations that don't require GL_DEDICATED_MEMORY_OBJECT_EXT.
                DrainErrors();
            }

            if (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32)
            {
                _glImportMemoryWin32HandleEXT(memObj, exportInfo.AllocationSize, GL_HANDLE_TYPE_OPAQUE_WIN32_EXT, exportInfo.MemoryHandle);
                uint err = _glGetError();
                if (err != GL_NO_ERROR)
                {
                    LastGlError = err;
                    return false;
                }
            }
            else
            {
                _glImportMemoryFdEXT(memObj, exportInfo.AllocationSize, GL_HANDLE_TYPE_OPAQUE_FD_EXT, (int)exportInfo.MemoryHandle);
                uint err = _glGetError();
                if (err != GL_NO_ERROR)
                {
                    LastGlError = err;
                    return false;
                }
                // Per GL_EXT_memory_object_fd spec, successful import transfers fd ownership to GL.
                memTransferredToGl = true;
            }

            _glGenTextures(1, &tex);
            if (tex == 0)
            {
                LastGlError = _glGetError();
                return false;
            }

            _glBindTexture(GL_TEXTURE_2D, tex);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_TILING_EXT, exportInfo.LinearTiling ? GL_LINEAR_TILING_EXT : GL_OPTIMAL_TILING_EXT);
            // Ignore tiling enum errors on drivers that ignore GL_TEXTURE_TILING_EXT.
            DrainErrors();

            _glTexStorageMem2DEXT(
                GL_TEXTURE_2D,
                1,
                glInternalFormat,
                exportInfo.Width,
                exportInfo.Height,
                memObj,
                exportInfo.MemoryOffset);
            uint storageErr = _glGetError();
            if (storageErr != GL_NO_ERROR)
            {
                LastGlError = storageErr;
                _glBindTexture(GL_TEXTURE_2D, 0);
                return false;
            }

            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_BASE_LEVEL, 0);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAX_LEVEL, 0);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            if (exportInfo.Format == PreviewTextureFormat.Bgra8Unorm)
            {
                _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_SWIZZLE_R, GL_BLUE);
                _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_SWIZZLE_B, GL_RED);
            }
            _glBindTexture(GL_TEXTURE_2D, 0);

            bool canImportSems = exportInfo.HasReadySemaphore && exportInfo.HasCompleteSemaphore &&
                ((exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32 && SupportsSemaphoreWin32) ||
                 (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueFd && SupportsSemaphoreFd));

            if (canImportSems)
            {
                uint* sems = stackalloc uint[2];
                sems[0] = sems[1] = 0;
                _glGenSemaphoresEXT(2, sems);
                readySem = sems[0];
                completeSem = sems[1];
                if (readySem != 0 && completeSem != 0)
                {
                    if (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32)
                    {
                        _glImportSemaphoreWin32HandleEXT(readySem, GL_HANDLE_TYPE_OPAQUE_WIN32_EXT, exportInfo.ReadySemaphoreHandle);
                        uint rErr = _glGetError();
                        _glImportSemaphoreWin32HandleEXT(completeSem, GL_HANDLE_TYPE_OPAQUE_WIN32_EXT, exportInfo.CompleteSemaphoreHandle);
                        uint cErr = _glGetError();
                        if (rErr != GL_NO_ERROR || cErr != GL_NO_ERROR)
                        {
                            _glDeleteSemaphoresEXT(2, sems);
                            readySem = completeSem = 0;
                        }
                    }
                    else
                    {
                        _glImportSemaphoreFdEXT(readySem, GL_HANDLE_TYPE_OPAQUE_FD_EXT, (int)exportInfo.ReadySemaphoreHandle);
                        uint rErr = _glGetError();
                        if (rErr == GL_NO_ERROR)
                        {
                            readySemTransferredToGl = true;
                            _glImportSemaphoreFdEXT(completeSem, GL_HANDLE_TYPE_OPAQUE_FD_EXT, (int)exportInfo.CompleteSemaphoreHandle);
                            uint cErr = _glGetError();
                            if (cErr == GL_NO_ERROR)
                            {
                                completeSemTransferredToGl = true;
                            }
                            else
                            {
                                _glDeleteSemaphoresEXT(2, sems);
                                readySem = completeSem = 0;
                            }
                        }
                        else
                        {
                            _glDeleteSemaphoresEXT(2, sems);
                            readySem = completeSem = 0;
                        }
                    }
                }
            }

            if (canImportSems && (readySem == 0 || completeSem == 0))
                return false;

            // Ensure multithreaded OpenGL drivers (e.g. AMD WGL) have completed opening the Win32 NT handles
            // before our finally block deterministically closes them via CloseHandle().
            if (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32 && _glFinish != null)
            {
                _glFinish();
            }

            long key = exportInfo.GenerationId != 0 ? exportInfo.GenerationId : tex;
            var imported = new VulkanGlImportedSurface(
                GenerationId: key,
                HandleType: exportInfo.HandleType,
                GlTexture: tex,
                GlMemoryObject: memObj,
                GlReadySemaphore: readySem,
                GlCompleteSemaphore: completeSem,
                EglImage: 0,
                Width: exportInfo.Width,
                Height: exportInfo.Height,
                Format: exportInfo.Format);
            _surfaces[key] = imported;
            surface = imported;
            LastGlError = GL_NO_ERROR;
            return true;
        }
        finally
        {
            if (surface == null)
            {
                if (exportInfo.HandleType == PreviewZeroCopyHandleType.VulkanOpaqueWin32 && _glFinish != null)
                {
                    _glFinish();
                }
                if (readySem != 0 && _glDeleteSemaphoresEXT != null)
                {
                    uint s = readySem;
                    _glDeleteSemaphoresEXT(1, &s);
                }
                if (completeSem != 0 && _glDeleteSemaphoresEXT != null)
                {
                    uint s = completeSem;
                    _glDeleteSemaphoresEXT(1, &s);
                }
                if (tex != 0 && _glDeleteTextures != null)
                {
                    uint t = tex;
                    _glDeleteTextures(1, &t);
                }
                if (memObj != 0 && _glDeleteMemoryObjectsEXT != null)
                {
                    uint m = memObj;
                    _glDeleteMemoryObjectsEXT(1, &m);
                }
            }

            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(
                ref exportInfo,
                memoryTransferredToGl: memTransferredToGl,
                readySemaphoreTransferredToGl: readySemTransferredToGl,
                completeSemaphoreTransferredToGl: completeSemTransferredToGl);
        }
    }

    private static bool TryMapGlInternalFormat(PreviewTextureFormat format, out uint glInternalFormat)
    {
        switch (format)
        {
            case PreviewTextureFormat.Rgba8Unorm:
            case PreviewTextureFormat.Bgra8Unorm:
                glInternalFormat = GL_RGBA8;
                return true;
            default:
                glInternalFormat = 0;
                return false;
        }
    }

    private bool TryImportDmaBufSurface(ref PreviewZeroCopyExportInfo exportInfo, out VulkanGlImportedSurface? surface)
    {
        surface = null;
        if (!SupportsEglDmaBufImport || _eglDisplay == 0 || _eglCreateImageKHR == null || _glEGLImageTargetTexture2DOES == null ||
            exportInfo.Format is not (PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm))
        {
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
            return false;
        }

        nint eglImage = 0;
        uint tex = 0;
        try
        {
            int fourcc = exportInfo.Format == PreviewTextureFormat.Bgra8Unorm ? DRM_FORMAT_ARGB8888 : DRM_FORMAT_ABGR8888;
            int pitch = exportInfo.RowPitchBytes > 0 ? (int)exportInfo.RowPitchBytes : checked(exportInfo.Width * 4);
            int* attribs = stackalloc int[17];
            int idx = 0;
            attribs[idx++] = EGL_WIDTH;
            attribs[idx++] = exportInfo.Width;
            attribs[idx++] = EGL_HEIGHT;
            attribs[idx++] = exportInfo.Height;
            attribs[idx++] = EGL_LINUX_DRM_FOURCC_EXT;
            attribs[idx++] = fourcc;
            attribs[idx++] = EGL_DMA_BUF_PLANE0_FD_EXT;
            attribs[idx++] = (int)exportInfo.MemoryHandle;
            attribs[idx++] = EGL_DMA_BUF_PLANE0_OFFSET_EXT;
            attribs[idx++] = (int)exportInfo.MemoryOffset;
            attribs[idx++] = EGL_DMA_BUF_PLANE0_PITCH_EXT;
            attribs[idx++] = pitch;
            if (SupportsEglDmaBufModifiers && exportInfo.DrmFormatModifier != 0)
            {
                attribs[idx++] = EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT;
                attribs[idx++] = unchecked((int)(exportInfo.DrmFormatModifier & 0xFFFFFFFFUL));
                attribs[idx++] = EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT;
                attribs[idx++] = unchecked((int)(exportInfo.DrmFormatModifier >> 32));
            }
            attribs[idx] = EGL_NONE;

            eglImage = _eglCreateImageKHR(_eglDisplay, 0, EGL_LINUX_DMA_BUF_EXT, 0, attribs);
            if (eglImage == 0)
            {
                return false;
            }

            DrainErrors();
            _glGenTextures(1, &tex);
            if (tex == 0)
            {
                return false;
            }

            _glBindTexture(GL_TEXTURE_2D, tex);
            _glEGLImageTargetTexture2DOES(GL_TEXTURE_2D, eglImage);
            uint err = _glGetError();
            if (err != GL_NO_ERROR)
            {
                LastGlError = err;
                _glBindTexture(GL_TEXTURE_2D, 0);
                return false;
            }

            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            _glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            _glBindTexture(GL_TEXTURE_2D, 0);

            if (_glFinish != null)
            {
                _glFinish();
            }

            long key = exportInfo.GenerationId != 0 ? exportInfo.GenerationId : tex;
            var imported = new VulkanGlImportedSurface(
                GenerationId: key,
                HandleType: PreviewZeroCopyHandleType.VulkanDmaBufFd,
                GlTexture: tex,
                GlMemoryObject: 0,
                GlReadySemaphore: 0,
                GlCompleteSemaphore: 0,
                EglImage: eglImage,
                Width: exportInfo.Width,
                Height: exportInfo.Height,
                Format: exportInfo.Format);
            _surfaces[key] = imported;
            surface = imported;
            LastGlError = GL_NO_ERROR;
            return true;
        }
        finally
        {
            if (surface == null)
            {
                if (tex != 0 && _glDeleteTextures != null)
                {
                    uint t = tex;
                    _glDeleteTextures(1, &t);
                }
                if (eglImage != 0 && _eglDestroyImageKHR != null)
                {
                    _ = _eglDestroyImageKHR(_eglDisplay, eglImage);
                }
            }

            // Per EGL_EXT_image_dma_buf_import spec, EGL does NOT take ownership of the fd.
            VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
        }
    }

    internal uint BeginSample(VulkanGlImportedSurface surface)
    {
        if (surface.HasExternalSemaphores && _glWaitSemaphoreEXT != null)
        {
            uint tex = surface.GlTexture;
            uint srcLayout = GL_LAYOUT_SHADER_READ_ONLY_EXT;
            _glWaitSemaphoreEXT(surface.GlReadySemaphore, 0, null, 1, &tex, &srcLayout);
        }
        return surface.GlTexture;
    }

    internal bool EndSample(VulkanGlImportedSurface surface, bool waitForGlCompletion = false)
    {
        if (surface.HasExternalSemaphores && _glSignalSemaphoreEXT != null)
        {
            uint tex = surface.GlTexture;
            uint dstLayout = GL_LAYOUT_COLOR_ATTACHMENT_EXT;
            _glSignalSemaphoreEXT(surface.GlCompleteSemaphore, 0, null, 1, &tex, &dstLayout);
            _glFlush();
            if (waitForGlCompletion && _glFinish != null)
            {
                _glFinish();
            }
            return true;
        }

        if (waitForGlCompletion)
        {
            if (_glFenceSync == null || _glClientWaitSync == null || _glDeleteSync == null)
                throw new NotSupportedException("The OpenGL viewport requires sync objects.");
            nint sync = _glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            if (sync == 0) throw new InvalidOperationException("OpenGL could not fence the viewport draw.");
            uint status = _glClientWaitSync(sync, GL_SYNC_FLUSH_COMMANDS_BIT, 2_000_000_000UL);
            _glDeleteSync(sync);
            if (status == GL_TIMEOUT_EXPIRED)
                throw new TimeoutException("The OpenGL viewport did not finish drawing the shared texture.");
            if (status is not (GL_ALREADY_SIGNALED or GL_CONDITION_SATISFIED))
                throw new InvalidOperationException($"OpenGL viewport synchronization failed (0x{status:X}).");
            return false;
        }

        _glFlush();
        return false;
    }

    internal void EvictSurface(long generationId)
    {
        if (_surfaces.Remove(generationId, out var surface))
        {
            if (_glFinish != null)
            {
                _glFinish();
            }
            DestroySurfaceResources(surface);
        }
    }

    internal void EvictStaleSurfaces(int activeWidth, int activeHeight, long keepGenerationId = 0)
    {
        if (_surfaces.Count == 0)
        {
            return;
        }

        List<long>? stale = null;
        foreach (var (genId, surf) in _surfaces)
        {
            if (genId != keepGenerationId && (surf.Width != activeWidth || surf.Height != activeHeight || _surfaces.Count >= 4))
            {
                stale ??= new List<long>(_surfaces.Count);
                stale.Add(genId);
            }
        }

        if (stale != null)
        {
            if (_glFinish != null)
            {
                _glFinish();
            }
            for (int i = 0; i < stale.Count; i++)
            {
                if (_surfaces.Remove(stale[i], out var s))
                {
                    DestroySurfaceResources(s);
                }
            }
        }
    }

    internal void ReleaseAllSurfaces()
    {
        if (_surfaces.Count == 0)
        {
            return;
        }

        if (_glFinish != null)
        {
            _glFinish();
        }
        foreach (var surf in _surfaces.Values)
        {
            DestroySurfaceResources(surf);
        }
        _surfaces.Clear();
    }

    private void DestroySurfaceResources(VulkanGlImportedSurface surf)
    {
        if (surf.GlReadySemaphore != 0 && _glDeleteSemaphoresEXT != null)
        {
            uint s = surf.GlReadySemaphore;
            _glDeleteSemaphoresEXT(1, &s);
        }
        if (surf.GlCompleteSemaphore != 0 && _glDeleteSemaphoresEXT != null)
        {
            uint s = surf.GlCompleteSemaphore;
            _glDeleteSemaphoresEXT(1, &s);
        }
        if (surf.GlTexture != 0 && _glDeleteTextures != null)
        {
            uint t = surf.GlTexture;
            _glDeleteTextures(1, &t);
        }
        if (surf.GlMemoryObject != 0 && _glDeleteMemoryObjectsEXT != null)
        {
            uint m = surf.GlMemoryObject;
            _glDeleteMemoryObjectsEXT(1, &m);
        }
        if (surf.EglImage != 0 && _eglDisplay != 0 && _eglDestroyImageKHR != null)
        {
            _ = _eglDestroyImageKHR(_eglDisplay, surf.EglImage);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReleaseAllSurfaces();
    }

    private void DrainErrors()
    {
        if (_glGetError == null) return;
        for (int i = 0; i < 16 && _glGetError() != GL_NO_ERROR; i++)
        {
        }
    }

    private static HashSet<string> QueryGlExtensions(
        delegate* unmanaged<uint, byte*> glGetString,
        delegate* unmanaged<uint, uint, byte*> glGetStringi,
        delegate* unmanaged<uint, int*, void> glGetIntegerv)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (glGetStringi != null)
        {
            int count = 0;
            glGetIntegerv(GL_NUM_EXTENSIONS, &count);
            for (uint i = 0; i < (uint)Math.Max(0, count); i++)
            {
                string ext = ReadUtf8(glGetStringi(GL_EXTENSIONS, i));
                if (ext.Length > 0)
                {
                    set.Add(ext);
                }
            }
        }

        if (set.Count == 0)
        {
            string all = ReadUtf8(glGetString(GL_EXTENSIONS));
            if (all.Length > 0)
            {
                foreach (string token in all.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    set.Add(token);
                }
            }
        }
        return set;
    }

    private static void QueryDeviceIdentity(
        Func<string, nint> getProcAddress,
        delegate* unmanaged<uint, int*, void> glGetIntegerv,
        out byte[][] deviceUuids,
        out byte[] driverUuid,
        out long deviceLuid,
        out bool hasDeviceLuid)
    {
        deviceUuids = Array.Empty<byte[]>();
        driverUuid = Array.Empty<byte>();
        deviceLuid = 0L;
        hasDeviceLuid = false;

        var getUnsignedBytev = (delegate* unmanaged<uint, byte*, void>)getProcAddress("glGetUnsignedBytevEXT");
        var getUnsignedBytei = (delegate* unmanaged<uint, uint, byte*, void>)getProcAddress("glGetUnsignedBytei_vEXT");
        if (getUnsignedBytev == null && getUnsignedBytei == null)
        {
            return;
        }

        if (getUnsignedBytei != null)
        {
            int numUuids = 0;
            glGetIntegerv(GL_NUM_DEVICE_UUIDS_EXT, &numUuids);
            if (numUuids > 0 && numUuids <= 16)
            {
                deviceUuids = new byte[numUuids][];
                for (int i = 0; i < numUuids; i++)
                {
                    var uuid = new byte[16];
                    fixed (byte* p = uuid)
                    {
                        getUnsignedBytei(GL_DEVICE_UUID_EXT, (uint)i, p);
                    }
                    deviceUuids[i] = uuid;
                }
            }
        }

        if (getUnsignedBytev != null)
        {
            var drv = new byte[16];
            fixed (byte* p = drv)
            {
                getUnsignedBytev(GL_DRIVER_UUID_EXT, p);
            }
            driverUuid = drv;

            if (OperatingSystem.IsWindows())
            {
                Span<byte> luidBytes = stackalloc byte[8];
                luidBytes.Clear();
                fixed (byte* p = luidBytes)
                {
                    getUnsignedBytev(GL_DEVICE_LUID_EXT, p);
                }
                long luid = MemoryMarshal.Read<long>(luidBytes);
                if (luid != 0L)
                {
                    deviceLuid = luid;
                    hasDeviceLuid = true;
                }
            }
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0) return false;
        }
        return true;
    }

    private static string ReadUtf8(byte* ptr) =>
        ptr == null ? string.Empty : Marshal.PtrToStringUTF8((nint)ptr) ?? string.Empty;

    internal static bool HasExtension(string? extensions, string requiredExtension)
    {
        if (string.IsNullOrWhiteSpace(extensions) || string.IsNullOrWhiteSpace(requiredExtension))
        {
            return false;
        }

        ReadOnlySpan<char> span = extensions.AsSpan();
        ReadOnlySpan<char> target = requiredExtension.AsSpan();
        int i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
            int start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i])) i++;
            if (i > start && span.Slice(start, i - start).Equals(target, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Reusable zero-allocation offscreen OpenGL FBO fullscreen-blit presenter for verifying and
/// benchmarking Vulkan zero-copy GPU textures against CPU staging/TexSubImage2D upload paths
/// without any Avalonia window or OpenTK dependency.
/// </summary>
internal sealed unsafe class VulkanGlZeroCopyOffscreenPresenter : IDisposable
{
    private const string BlitVertexShaderGlsl = """
        #version 330 core
        out vec2 vUv;
        void main()
        {
            vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
            vUv = p;
            gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    // Matches MeshPreviewControl.fsSceneShaderUnifiedPresent (samples top-down Vulkan image at 1.0 - vUv.y).
    private const string BlitFragmentShaderGlsl = """
        #version 330 core
        in vec2 vUv;
        uniform sampler2D uColor;
        layout(location = 0) out vec4 fragColor;
        void main()
        {
            vec2 uv = vec2(vUv.x, 1.0 - vUv.y);
            fragColor = texture(uColor, uv);
        }
        """;

    private readonly OpenGlOffscreenContext _ctx;
    private readonly GlDispatchTable _gl;
    private uint _program;
    private int _uColorLoc;
    private uint _vao;
    private uint _fbo;
    private uint _fboColorTex;
    private int _fboWidth;
    private int _fboHeight;
    private uint _uploadTex;
    private int _uploadWidth;
    private int _uploadHeight;
    private bool _disposed;

    internal VulkanGlZeroCopyOffscreenPresenter(OpenGlOffscreenContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        _ctx = ctx;
        _gl = ctx.Gl;
        using (_ctx.EnterScope())
        {
            uint vs = _gl.CompileShaderStage(GlDispatchTable.GL_VERTEX_SHADER, BlitVertexShaderGlsl);
            uint fs = _gl.CompileShaderStage(GlDispatchTable.GL_FRAGMENT_SHADER, BlitFragmentShaderGlsl);
            try
            {
                Span<uint> stages = stackalloc uint[] { vs, fs };
                _program = _gl.LinkProgramStages(stages);
            }
            finally
            {
                _gl.DeleteShader(vs);
                _gl.DeleteShader(fs);
            }
            _uColorLoc = _gl.GetUniformLocationUtf8(_program, "uColor");
            _vao = _gl.GenVertexArray();
            _fbo = _gl.GenFramebuffer();
        }
    }

    private void EnsureFbo(int width, int height)
    {
        if (_fboColorTex != 0 && _fboWidth == width && _fboHeight == height)
        {
            return;
        }
        if (_fboColorTex != 0)
        {
            _gl.DeleteTexture(_fboColorTex);
            _fboColorTex = 0;
        }
        _fboColorTex = _gl.GenTexture();
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, _fboColorTex);
        _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, (int)GlDispatchTable.GL_RGBA8, width, height, 0,
            GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, _fbo);
        _gl.FramebufferTexture2D(GlDispatchTable.GL_FRAMEBUFFER, GlDispatchTable.GL_COLOR_ATTACHMENT0,
            GlDispatchTable.GL_TEXTURE_2D, _fboColorTex, 0);
        uint status = _gl.CheckFramebufferStatus(GlDispatchTable.GL_FRAMEBUFFER);
        if (status != GlDispatchTable.GL_FRAMEBUFFER_COMPLETE)
        {
            throw new InvalidOperationException($"GL present FBO incomplete: 0x{status:X4}.");
        }
        _fboWidth = width;
        _fboHeight = height;
    }

    internal void EnsureUploadTexture(int width, int height)
    {
        if (_uploadTex != 0 && _uploadWidth == width && _uploadHeight == height)
        {
            return;
        }
        if (_uploadTex == 0)
        {
            _uploadTex = _gl.GenTexture();
        }
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, _uploadTex);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_BASE_LEVEL, 0);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAX_LEVEL, 0);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MIN_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_MAG_FILTER, (int)GlDispatchTable.GL_NEAREST);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_WRAP_S, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
        _gl.TexParameteri(GlDispatchTable.GL_TEXTURE_2D, GlDispatchTable.GL_TEXTURE_WRAP_T, (int)GlDispatchTable.GL_CLAMP_TO_EDGE);
        _gl.TexImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, (int)GlDispatchTable.GL_RGBA8, width, height, 0,
            GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, null);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, 0);
        _uploadWidth = width;
        _uploadHeight = height;
    }

    internal void UploadCpuAndBlit(ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        EnsureUploadTexture(width, height);
        _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, _uploadTex);
        _gl.PixelStorei(GlDispatchTable.GL_UNPACK_ALIGNMENT, 1);
        fixed (byte* p = rgbaPixels)
        {
            _gl.TexSubImage2D(GlDispatchTable.GL_TEXTURE_2D, 0, 0, 0, width, height,
                GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, p);
        }
        BlitOnly(_uploadTex, width, height);
        _gl.Finish();
    }

    internal void BlitOnly(uint sourceGlTex, int width, int height)
    {
        EnsureFbo(width, height);
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, _fbo);
        uint att = GlDispatchTable.GL_COLOR_ATTACHMENT0;
        _gl.DrawBuffers(1, &att);
        _gl.Viewport(0, 0, width, height);
        _gl.Disable(GlDispatchTable.GL_DEPTH_TEST);
        _gl.Disable(GlDispatchTable.GL_CULL_FACE);
        _gl.Disable(GlDispatchTable.GL_BLEND);

        _gl.UseProgram(_program);
        _gl.ActiveTexture(GlDispatchTable.GL_TEXTURE0);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, sourceGlTex);
        if (_uColorLoc >= 0) _gl.Uniform1i(_uColorLoc, 0);
        _gl.BindVertexArray(_vao);
        _gl.DrawArrays(GlDispatchTable.GL_TRIANGLES, 0, 3);
        _gl.BindVertexArray(0);
        _gl.BindTexture(GlDispatchTable.GL_TEXTURE_2D, 0);
        _gl.UseProgram(0);
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);
    }

    internal byte[] BlitAndReadTopDown(uint sourceGlTex, int width, int height)
    {
        BlitOnly(sourceGlTex, width, height);
        _gl.Finish();

        int rowBytes = checked(width * 4);
        var bottomUp = new byte[checked(rowBytes * height)];
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, _fbo);
        _gl.ReadBuffer(GlDispatchTable.GL_COLOR_ATTACHMENT0);
        _gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
        fixed (byte* p = bottomUp)
        {
            _gl.ReadPixels(0, 0, width, height, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE, p);
        }
        _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);
        _gl.CheckError("BlitAndReadTopDown");

        // Flip GL bottom-up framebuffer readback back to top-down row order to compare with Vulkan ReadPixels.
        var topDown = new byte[bottomUp.Length];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(bottomUp, (height - 1 - y) * rowBytes, topDown, y * rowBytes, rowBytes);
        }
        return topDown;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        using (_ctx.EnterScope())
        {
            _gl.BindFramebuffer(GlDispatchTable.GL_FRAMEBUFFER, 0);
            _gl.BindVertexArray(0);
            _gl.UseProgram(0);
            if (_uploadTex != 0) _gl.DeleteTexture(_uploadTex);
            if (_fboColorTex != 0) _gl.DeleteTexture(_fboColorTex);
            if (_fbo != 0) _gl.DeleteFramebuffer(_fbo);
            if (_vao != 0) _gl.DeleteVertexArray(_vao);
            if (_program != 0) _gl.DeleteProgram(_program);
        }
    }
}
