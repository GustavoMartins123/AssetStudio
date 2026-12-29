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
    private const uint GL_WAIT_FAILED = 0x911D;
    private const ulong GL_TIMEOUT_IGNORED = ulong.MaxValue;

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

    private sealed class SharedGlFence(nint handle, int refCount)
    {
        internal nint Handle = handle;
        internal int RefCount = refCount;
    }

    private readonly record struct PendingGlSurfaceRetirement(VulkanGlImportedSurface Surface, SharedGlFence? Fence);
    private readonly Dictionary<long, VulkanGlImportedSurface> _surfaces = new();
    private readonly List<PendingGlSurfaceRetirement> _retiredSurfaces = new();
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

    private readonly delegate* unmanaged<nint> _getCurrentContext;
    private readonly nint _ownerContext;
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
        _getCurrentContext = ResolveCurrentContextProc(getProcAddress);
        _ownerContext = _getCurrentContext != null ? _getCurrentContext() : 0;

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

        DrainRetiredSurfaces(waitForAll: false);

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
                            LastGlError = rErr != GL_NO_ERROR ? rErr : cErr;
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
                                LastGlError = cErr;
                                _glDeleteSemaphoresEXT(2, sems);
                                readySem = completeSem = 0;
                            }
                        }
                        else
                        {
                            LastGlError = rErr;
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

            _glFlush();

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
        DrainRetiredSurfaces(waitForAll: false);
        if (surface.HasExternalSemaphores && _glSignalSemaphoreEXT != null)
        {
            uint tex = surface.GlTexture;
            uint dstLayout = GL_LAYOUT_SHADER_READ_ONLY_EXT;
            _glSignalSemaphoreEXT(surface.GlCompleteSemaphore, 0, null, 1, &tex, &dstLayout);
            _glFlush();
            if (waitForGlCompletion)
            {
                WaitForGlFenceOrFinish();
            }
            return true;
        }

        if (waitForGlCompletion)
        {
            WaitForGlFenceSyncRequired();
            return false;
        }

        _glFlush();
        return false;
    }

    private void WaitForGlFenceOrFinish()
    {
        if (_glFenceSync != null && _glClientWaitSync != null && _glDeleteSync != null)
        {
            nint sync = _glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            if (sync != 0)
            {
                try
                {
                    uint status = _glClientWaitSync(sync, GL_SYNC_FLUSH_COMMANDS_BIT, GL_TIMEOUT_IGNORED);
                    if (status is GL_ALREADY_SIGNALED or GL_CONDITION_SATISFIED)
                    {
                        return;
                    }
                }
                finally
                {
                    _glDeleteSync(sync);
                }
            }
        }
        if (_glFinish != null)
        {
            _glFinish();
        }
    }

    private void WaitForGlFenceSyncRequired()
    {
        if (_glFenceSync == null || _glClientWaitSync == null || _glDeleteSync == null)
            throw new NotSupportedException("The OpenGL viewport requires sync objects.");
        nint sync = _glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
        if (sync == 0) throw new InvalidOperationException("OpenGL could not fence the viewport draw.");
        uint status;
        try
        {
            status = _glClientWaitSync(sync, GL_SYNC_FLUSH_COMMANDS_BIT, GL_TIMEOUT_IGNORED);
        }
        finally
        {
            _glDeleteSync(sync);
        }
        if (status is not (GL_ALREADY_SIGNALED or GL_CONDITION_SATISFIED))
        {
            if (status == GL_WAIT_FAILED && _glFinish != null)
            {
                _glFinish();
                return;
            }
            throw new InvalidOperationException($"OpenGL viewport synchronization failed (0x{status:X}).");
        }
    }

    private void DrainRetiredSurfaces(bool waitForAll)
    {
        if (_retiredSurfaces.Count == 0)
        {
            return;
        }
        int write = 0;
        bool fallbackFinished = false;
        for (int i = 0; i < _retiredSurfaces.Count; i++)
        {
            var entry = _retiredSurfaces[i];
            var fence = entry.Fence;
            if (fence == null || fence.Handle == 0 || _glClientWaitSync == null || _glDeleteSync == null)
            {
                if (waitForAll && !fallbackFinished && _glFinish != null)
                {
                    _glFinish();
                    fallbackFinished = true;
                }
                DestroySurfaceResources(entry.Surface);
                continue;
            }
            uint status = waitForAll
                ? (fallbackFinished ? GL_ALREADY_SIGNALED : _glClientWaitSync(fence.Handle, GL_SYNC_FLUSH_COMMANDS_BIT, GL_TIMEOUT_IGNORED))
                : _glClientWaitSync(fence.Handle, 0u, 0UL);
            if (status is not (GL_ALREADY_SIGNALED or GL_CONDITION_SATISFIED))
            {
                if (!waitForAll)
                {
                    _retiredSurfaces[write++] = entry;
                    continue;
                }
                if (!fallbackFinished)
                {
                    if (_glFinish == null)
                    {
                        Logger.Warning("VulkanGlZeroCopyInterop.DrainRetiredSurfaces could not confirm GPU fence completion and glFinish is unavailable; retaining retired GL surface.");
                        _retiredSurfaces[write++] = entry;
                        continue;
                    }
                    _glFinish();
                    fallbackFinished = true;
                }
            }
            if (--fence.RefCount <= 0 && fence.Handle != 0)
            {
                _glDeleteSync(fence.Handle);
                fence.Handle = 0;
            }
            DestroySurfaceResources(entry.Surface);
        }
        if (write < _retiredSurfaces.Count)
        {
            _retiredSurfaces.RemoveRange(write, _retiredSurfaces.Count - write);
        }
    }

    internal void EvictSurface(long generationId)
    {
        DrainRetiredSurfaces(waitForAll: false);
        if (_surfaces.Remove(generationId, out var surface))
        {
            if (_glFenceSync != null && _glClientWaitSync != null && _glDeleteSync != null)
            {
                nint fence = _glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
                _glFlush();
                if (fence != 0)
                {
                    _retiredSurfaces.Add(new PendingGlSurfaceRetirement(surface, new SharedGlFence(fence, 1)));
                    return;
                }
            }
            if (_glFinish != null)
            {
                _glFinish();
            }
            DestroySurfaceResources(surface);
        }
    }

    internal void EvictStaleSurfaces(int activeWidth, int activeHeight, long keepGenerationId = 0)
    {
        DrainRetiredSurfaces(waitForAll: false);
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
            if (_glFenceSync != null && _glClientWaitSync != null && _glDeleteSync != null)
            {
                nint fenceHandle = _glFenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
                _glFlush();
                if (fenceHandle != 0)
                {
                    var sharedFence = new SharedGlFence(fenceHandle, 0);
                    for (int i = 0; i < stale.Count; i++)
                    {
                        if (_surfaces.Remove(stale[i], out var s))
                        {
                            sharedFence.RefCount++;
                            _retiredSurfaces.Add(new PendingGlSurfaceRetirement(s, sharedFence));
                        }
                    }
                    if (sharedFence.RefCount == 0)
                    {
                        _glDeleteSync(sharedFence.Handle);
                        sharedFence.Handle = 0;
                    }
                    return;
                }
            }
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
        if (_surfaces.Count == 0 && _retiredSurfaces.Count == 0)
        {
            return;
        }

        if (_getCurrentContext == null || _ownerContext == 0)
        {
            Logger.Warning("VulkanGlZeroCopyInterop.ReleaseAllSurfaces cannot verify its owning OpenGL context; skipping GL deletes to avoid cross-context corruption.");
            _surfaces.Clear();
            _retiredSurfaces.Clear();
            return;
        }
        nint current = _getCurrentContext();
        if (current == 0 || current != _ownerContext)
        {
            Logger.Warning("VulkanGlZeroCopyInterop.ReleaseAllSurfaces called without its owning OpenGL context current; skipping GL deletes to avoid cross-context corruption.");
            _surfaces.Clear();
            _retiredSurfaces.Clear();
            return;
        }

        DrainRetiredSurfaces(waitForAll: true);
        if (_surfaces.Count == 0)
        {
            return;
        }

        WaitForGlFenceOrFinish();
        foreach (var surf in _surfaces.Values)
        {
            DestroySurfaceResources(surf);
        }
        _surfaces.Clear();
    }

    private static delegate* unmanaged<nint> ResolveCurrentContextProc(Func<string, nint> getProcAddress)
    {
        nint proc = getProcAddress("eglGetCurrentContext");
        if (proc == 0)
        {
            proc = getProcAddress("glXGetCurrentContext");
        }
        if (proc == 0 && OperatingSystem.IsWindows())
        {
            if (NativeLibrary.TryLoad("opengl32.dll", out nint opengl32) &&
                NativeLibrary.TryGetExport(opengl32, "wglGetCurrentContext", out nint wglProc))
            {
                proc = wglProc;
            }
        }
        return (delegate* unmanaged<nint>)proc;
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
