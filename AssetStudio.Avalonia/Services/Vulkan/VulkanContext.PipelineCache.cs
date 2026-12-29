using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.SpirV;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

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

    internal static string ComputePipelineCacheBlobName(
        uint vendorId,
        uint deviceId,
        ReadOnlySpan<byte> pipelineCacheUuid)
    {
        ReadOnlySpan<byte> uuid = pipelineCacheUuid.Length >= 16 ? pipelineCacheUuid.Slice(0, 16) : pipelineCacheUuid;
        return $"vulkan-pipeline-cache-{vendorId:x8}-{deviceId:x8}-{Convert.ToHexStringLower(uuid)}";
    }

    internal static ShaderContentDigest ComputePipelineCacheStampDigest(
        uint vendorId,
        uint deviceId,
        uint driverVersion,
        ReadOnlySpan<byte> pipelineCacheUuid,
        string deviceName,
        uint targetApiVersion,
        VulkanContextCapabilities caps,
        VulkanShaderTargetProfile targetProfile,
        IReadOnlyCollection<string> enabledDeviceExtensions,
        in VkPhysicalDeviceFeatures enabledFeatures,
        string codeFingerprint)
    {
        ReadOnlySpan<byte> uuid = pipelineCacheUuid.Length >= 16 ? pipelineCacheUuid.Slice(0, 16) : pipelineCacheUuid;
        string uuidHex = Convert.ToHexStringLower(uuid);

        ShaderContentDigest hardwareDigest = new ShaderCacheHardwareFingerprint(
            VendorId: vendorId,
            DeviceId: deviceId,
            DriverVersion: driverVersion,
            DriverInfo: string.Empty,
            PipelineCacheUuid: uuidHex,
            DeviceName: deviceName).ComputeDigest();

        ShaderContentDigest capabilityDigest = VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(
            targetProfile,
            enableDynamicDescriptorIndexing: caps.BindlessTextures,
            enableTypedBuffers: caps.BindlessTextures || targetProfile.MaxSpirVVersion >= SpirVConstants.Version15);

        ShaderContentDigest extensionsDigest = ShaderContentDigest.ComputeStringsCanonical(enabledDeviceExtensions);
        ShaderContentDigest configurationDigest;
        using (var builder = ShaderDigestBuilder.Create())
        {
            builder.AppendUInt32(targetApiVersion);
            builder.AppendDigest(extensionsDigest);
            builder.AppendBool(enabledFeatures.FullDrawIndexUint32 != 0);
            builder.AppendBool(enabledFeatures.ImageCubeArray != 0);
            builder.AppendBool(enabledFeatures.MultiDrawIndirect != 0);
            builder.AppendBool(enabledFeatures.DrawIndirectFirstInstance != 0);
            builder.AppendBool(enabledFeatures.ShaderSampledImageArrayDynamicIndexing != 0);
            builder.AppendBool(enabledFeatures.IndependentBlend != 0);
            builder.AppendBool(enabledFeatures.GeometryShader != 0);
            builder.AppendBool(enabledFeatures.TessellationShader != 0);
            builder.AppendBool(enabledFeatures.DepthClamp != 0);
            builder.AppendBool(enabledFeatures.FillModeNonSolid != 0);
            builder.AppendBool(enabledFeatures.SamplerAnisotropy != 0);
            builder.AppendBool(enabledFeatures.TextureCompressionETC2 != 0);
            builder.AppendBool(enabledFeatures.TextureCompressionASTC_LDR != 0);
            builder.AppendBool(enabledFeatures.TextureCompressionBC != 0);
            builder.AppendBool(enabledFeatures.VertexPipelineStoresAndAtomics != 0);
            builder.AppendBool(enabledFeatures.FragmentStoresAndAtomics != 0);
            builder.AppendBool(enabledFeatures.ShaderImageGatherExtended != 0);
            builder.AppendBool(enabledFeatures.ShaderStorageImageExtendedFormats != 0);
            builder.AppendBool(enabledFeatures.ShaderStorageImageReadWithoutFormat != 0);
            builder.AppendBool(enabledFeatures.ShaderStorageImageWriteWithoutFormat != 0);
            builder.AppendBool(enabledFeatures.ShaderClipDistance != 0);
            builder.AppendBool(enabledFeatures.ShaderCullDistance != 0);
            builder.AppendBool(enabledFeatures.SampleRateShading != 0);
            builder.AppendBool(enabledFeatures.MultiViewport != 0);
            builder.AppendBool(enabledFeatures.DualSrcBlend != 0);
            builder.AppendBool(caps.SupportsNegativeViewportHeight);
            builder.AppendBool(caps.IsPortabilitySubset);
            builder.AppendBool(caps.SupportsImageViewFormatSwizzle);
            builder.AppendBool(caps.SupportsMutableComparisonSamplers);
            builder.AppendBool(caps.SupportsPointPolygons);
            builder.AppendBool(caps.SupportsImageViewFormatReinterpretation);
            builder.AppendBool(caps.SupportsPartiallyBoundDescriptors);
            builder.AppendBool(caps.SupportsUpdateAfterBindSampledImages);
            builder.AppendBool(caps.SupportsVariableDescriptorCount);
            builder.AppendBool(caps.SupportsDepthClamp);
            builder.AppendBool(caps.SupportsIndependentBlend);
            builder.AppendBool(caps.SupportsD32Sfloat);
            builder.AppendBool(caps.SupportsD24UnormS8Uint);
            builder.AppendBool(caps.SupportsR5G6B5);
            builder.AppendBool(caps.SupportsCompute);
            builder.AppendBool(caps.MultiDrawIndirect);
            builder.AppendBool(caps.DrawIndirectCount);
            builder.AppendBool(caps.SupportsZeroCopyPresentation);
            builder.AppendInt32(caps.MaxMsaaSamples);
            builder.AppendInt32(caps.MaxBindlessTextures);
            builder.AppendInt32(caps.MaxColorAttachments);
            configurationDigest = builder.Finish();
        }

        string translatorVersion = string.Concat(
            VulkanDxbcToSpirVTranslator.TranslatorVersion, "|",
            DxilToSpirVTranslator.TranslatorVersion, "|",
            VulkanSpirVReflector.ReflectorVersion, "|",
            VulkanShaderTranslator.GlslTranslatorVersion);

        return ShaderCacheInvalidationStamp.Create(
            translatorVersion: translatorVersion,
            backendKind: ShaderCacheBackendKind.Vulkan,
            configurationFingerprint: configurationDigest,
            capabilityFingerprint: capabilityDigest,
            hardwareFingerprint: hardwareDigest,
            externalToolFingerprint: string.Empty,
            codeFingerprintOverride: codeFingerprint).ComputeDigest();
    }

    internal static byte[]? TryLoadNamespacedPipelineCacheData(
        IShaderArtifactShareHub diskHub,
        string blobName,
        ShaderContentDigest stampDigest,
        uint expectedVendorId,
        uint expectedDeviceId,
        ReadOnlySpan<byte> expectedUuid)
    {
        ArgumentNullException.ThrowIfNull(diskHub);
        if (string.IsNullOrWhiteSpace(blobName))
        {
            return null;
        }

        if (!diskHub.TryReadNamedDiskBlob(blobName, stampDigest, out byte[] bytes))
        {
            return null;
        }

        if (IsValidPipelineCacheHeader(bytes, expectedVendorId, expectedDeviceId, expectedUuid))
        {
            return bytes;
        }

        diskHub.TryDeleteDiskArtifact(ShaderDiskArtifactKind.VulkanPipelineCache, PersistentShaderDiskCache.ComputeNamedBlobKey(blobName));
        return null;
    }

    internal static byte[]? TryLoadNamespacedPipelineCacheData(
        PersistentShaderDiskCache diskCache,
        string blobName,
        ShaderContentDigest stampDigest,
        uint expectedVendorId,
        uint expectedDeviceId,
        ReadOnlySpan<byte> expectedUuid)
    {
        ArgumentNullException.ThrowIfNull(diskCache);
        if (string.IsNullOrWhiteSpace(blobName))
        {
            return null;
        }

        if (!diskCache.TryReadNamedBlob(blobName, stampDigest, out byte[] bytes, ShaderDiskArtifactKind.VulkanPipelineCache))
        {
            return null;
        }

        if (IsValidPipelineCacheHeader(bytes, expectedVendorId, expectedDeviceId, expectedUuid))
        {
            return bytes;
        }

        diskCache.TryDelete(ShaderDiskArtifactKind.VulkanPipelineCache, PersistentShaderDiskCache.ComputeNamedBlobKey(blobName));
        return null;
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
        bool saved;
        if (!string.IsNullOrWhiteSpace(cachePathOverride))
        {
            saved = VulkanPipelineCacheStorage.WriteAtomically(data, cachePathOverride);
        }
        else if (_pipelineDiskCache != null && !string.IsNullOrEmpty(_pipelineCacheBlobName))
        {
            saved = _pipelineDiskCache.WriteNamedBlobSynchronous(
                _pipelineCacheBlobName,
                _pipelineCacheStampDigest,
                data,
                ShaderDiskArtifactKind.VulkanPipelineCache);
        }
        else if (_pipelineDiskHub != null && !string.IsNullOrEmpty(_pipelineCacheBlobName))
        {
            _pipelineDiskHub.WriteNamedDiskBlobSynchronous(
                _pipelineCacheBlobName,
                _pipelineCacheStampDigest,
                data);
            saved = true;
        }
        else
        {
            saved = VulkanPipelineCacheStorage.WriteAtomically(data, GetDefaultPipelineCachePath());
        }
        if (saved)
        {
            Interlocked.Exchange(ref _pipelineCacheDirty, 0);
            _loadedPipelineCacheSize = (nuint)data.Length;
            _observedPipelineCacheSize = (nuint)data.Length;
        }
        return saved;
    }
}
