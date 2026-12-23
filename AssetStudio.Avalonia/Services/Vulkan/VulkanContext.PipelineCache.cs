using System;
using System.Buffers.Binary;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;
using System.IO;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanContext
{
    internal static string GetDefaultPipelineCachePath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AssetStudio",
            "VulkanPipelineCache.bin");

    internal static bool IsValidPipelineCacheHeader(
        ReadOnlySpan<byte> data,
        uint expectedVendorId,
        uint expectedDeviceId,
        ReadOnlySpan<byte> expectedUuid)
    {
        if (data.Length < 32 || expectedUuid.Length < 16)
        {
            return false;
        }
        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
        uint headerVersion = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        uint vendorId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        uint deviceId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        if (headerLength < 32 || headerLength > (uint)data.Length || headerVersion != 1u)
        {
            return false;
        }
        if (vendorId != expectedVendorId || deviceId != expectedDeviceId)
        {
            return false;
        }
        return data.Slice(16, 16).SequenceEqual(expectedUuid.Slice(0, 16));
    }

    internal static byte[]? TryLoadValidatedPipelineCacheData(
        string cachePath,
        uint expectedVendorId,
        uint expectedDeviceId,
        ReadOnlySpan<byte> expectedUuid)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(cachePath) || !File.Exists(cachePath))
            {
                return null;
            }
            byte[] bytes = File.ReadAllBytes(cachePath);
            return IsValidPipelineCacheHeader(bytes, expectedVendorId, expectedDeviceId, expectedUuid)
                ? bytes
                : null;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load Vulkan pipeline cache from '{cachePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    private nuint _observedPipelineCacheSize;

    internal long QueryPipelineCacheSizeBytes()
    {
        if (_device == 0 || _pipelineCache == 0 || _dev.GetPipelineCacheData == null)
        {
            return 0L;
        }
        if (Volatile.Read(ref _pipelineCacheDirty) == 0 && _observedPipelineCacheSize > 0)
        {
            return (long)Math.Min((ulong)_observedPipelineCacheSize, (ulong)long.MaxValue);
        }
        nuint dataSize = 0;
        if (_dev.GetPipelineCacheData(_device, _pipelineCache, &dataSize, null) == VK_SUCCESS)
        {
            _observedPipelineCacheSize = dataSize;
            return (long)Math.Min((ulong)dataSize, (ulong)long.MaxValue);
        }
        return (long)Math.Min((ulong)_loadedPipelineCacheSize, (ulong)long.MaxValue);
    }

    private byte[]? ExtractPipelineCacheData(bool onlyIfDirtyOrGrown)
    {
        if (_device == 0 || _pipelineCache == 0 || _dev.GetPipelineCacheData == null)
        {
            return null;
        }
        try
        {
            nuint dataSize = 0;
            if (_dev.GetPipelineCacheData(_device, _pipelineCache, &dataSize, null) != VK_SUCCESS || dataSize < 32)
            {
                return null;
            }
            if (onlyIfDirtyOrGrown && Volatile.Read(ref _pipelineCacheDirty) == 0 && dataSize <= _loadedPipelineCacheSize)
            {
                return null;
            }
            byte[] data = new byte[checked((int)dataSize)];
            fixed (byte* pData = data)
            {
                nuint written = dataSize;
                if (_dev.GetPipelineCacheData(_device, _pipelineCache, &written, pData) != VK_SUCCESS || written < 32)
                {
                    return null;
                }
                if ((int)written < data.Length)
                {
                    Array.Resize(ref data, (int)written);
                }
            }

            return IsValidPipelineCacheHeader(data, _vendorId, _deviceId, _pipelineCacheUuid)
                ? data
                : null;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to extract Vulkan pipeline cache data: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    internal bool TrySavePipelineCache(string? cachePathOverride = null) =>
        SaveSnapshot(cachePathOverride, onlyIfDirtyOrGrown: false);

    internal bool TrySavePipelineCacheIfDirty(string? cachePathOverride = null) =>
        SaveSnapshot(cachePathOverride, onlyIfDirtyOrGrown: true);

    private bool SaveSnapshot(string? cachePathOverride, bool onlyIfDirtyOrGrown)
    {
        byte[]? data = ExtractPipelineCacheData(onlyIfDirtyOrGrown);
        if (data == null)
        {
            return false;
        }
        string targetPath = string.IsNullOrWhiteSpace(cachePathOverride) ? GetDefaultPipelineCachePath() : cachePathOverride;
        bool saved = VulkanPipelineCacheStorage.WriteAtomically(data, targetPath);
        if (saved)
        {
            Interlocked.Exchange(ref _pipelineCacheDirty, 0);
            _loadedPipelineCacheSize = (nuint)data.Length;
            _observedPipelineCacheSize = (nuint)data.Length;
        }
        return saved;
    }
}
