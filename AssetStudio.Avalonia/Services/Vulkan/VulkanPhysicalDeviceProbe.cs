using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanContextCapabilities(
    int ApiMajor,
    int ApiMinor,
    int ApiPatch,
    string DeviceName,
    uint VendorId,
    uint DeviceId,
    uint DeviceType,
    bool IsSoftwareRenderer,
    bool SupportsCompute,
    bool SupportsGeometryShader,
    bool SupportsTessellationShader,
    bool SupportsDepthClamp,
    bool SupportsAnisotropy,
    float MaxAnisotropy,
    bool SupportsTextureCompressionBc,
    bool DrawIndirectCount,
    bool AsyncCompute,
    bool BindlessTextures,
    bool MultiDrawIndirect,
    bool DrawIndirectFirstInstance,
    bool SupportsIndependentBlend,
    bool SupportsFragmentStoresAndAtomics,
    bool SupportsMirrorClampToEdge,
    int MaxColorAttachments,
    int MaxMsaaSamples,
    bool SupportsD24UnormS8Uint,
    bool SupportsD32SfloatS8Uint,
    bool SupportsD32Sfloat,
    bool SupportsR5G6B5,
    bool SupportsB4G4R4A4,
    bool SupportsR4G4B4A4,
    bool SupportsPartiallyBoundDescriptors = false,
    bool SupportsUpdateAfterBindSampledImages = false,
    bool SupportsVariableDescriptorCount = false,
    int MaxBindlessTextures = 0,
    uint MaxDrawIndirectCount = 0,
    bool SupportsShaderOutputLayer = false,
    bool SupportsZeroCopyPresentation = false,
    PreviewZeroCopyHandleType ZeroCopyHandleType = PreviewZeroCopyHandleType.None,
    bool SupportsZeroCopyExternalSemaphores = false,
    bool SupportsDmaBufExport = false,
    bool SupportsTextureCompressionEtc2 = false,
    bool SupportsTextureCompressionAstcLdr = false,
    bool SupportsMemoryBudget = false,
    bool IsUnifiedMemory = false,
    GpuMemoryArchitecture MemoryArchitecture = GpuMemoryArchitecture.Unknown,
    bool SupportsShaderOutputViewportIndex = false,
    uint MaxBoundDescriptorSets = 0u,
    bool SupportsNegativeViewportHeight = true,
    bool SupportsImageGatherExtended = false,
    bool SupportsClipDistance = false,
    bool SupportsCullDistance = false,
    bool SupportsSampleRateShading = false,
    bool SupportsMultiViewport = false,
    bool SupportsDualSrcBlend = false,
    bool SupportsStorageImageReadWithoutFormat = false,
    bool SupportsStorageImageWriteWithoutFormat = false,
    bool IsPortabilitySubset = false,
    bool SupportsImageViewFormatSwizzle = true,
    bool SupportsMutableComparisonSamplers = true,
    bool SupportsPointPolygons = true,
    bool SupportsImageViewFormatReinterpretation = true,
    uint MinVertexInputBindingStrideAlignment = 1u);

internal static unsafe class VulkanPhysicalDeviceProbe
{
    internal static bool TrySelectPhysicalDevice(
        InstanceDispatch inst,
        nint[] physicalDevices,
        bool preferSoftware,
        long? preferredAdapterLuid,
        out nint selectedDevice,
        out uint selectedQueueFamily,
        out bool selectedSupportsCompute,
        out VkPhysicalDeviceProperties selectedProps,
        out VkPhysicalDeviceFeatures selectedFeatures,
        out HashSet<string> selectedExtensions)
    {
        selectedDevice = 0;
        selectedQueueFamily = 0;
        selectedSupportsCompute = false;
        selectedProps = default;
        selectedFeatures = default;
        selectedExtensions = new HashSet<string>(StringComparer.Ordinal);
        int bestScore = int.MinValue;

        foreach (nint candidate in physicalDevices)
        {
            VkPhysicalDeviceProperties props = default;
            inst.GetPhysicalDeviceProperties(candidate, &props);

            VkPhysicalDeviceFeatures features = default;
            inst.GetPhysicalDeviceFeatures(candidate, &features);

            uint qCount = 0;
            inst.GetPhysicalDeviceQueueFamilyProperties(candidate, &qCount, null);
            if (qCount == 0)
            {
                continue;
            }

            var qProps = new VkQueueFamilyProperties[qCount];
            fixed (VkQueueFamilyProperties* pQ = qProps)
            {
                inst.GetPhysicalDeviceQueueFamilyProperties(candidate, &qCount, pQ);
            }

            int bestQueue = -1;
            bool queueHasCompute = false;
            for (int q = 0; q < qCount; q++)
            {
                if (qProps[q].QueueCount == 0)
                {
                    continue;
                }
                uint flags = qProps[q].QueueFlags;
                if ((flags & (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT)) == (VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT))
                {
                    bestQueue = q;
                    queueHasCompute = true;
                    break;
                }
                if ((flags & VK_QUEUE_GRAPHICS_BIT) != 0 && bestQueue < 0)
                {
                    bestQueue = q;
                }
            }

            if (bestQueue < 0)
            {
                continue;
            }

            string name = ReadFixedUtf8(props.DeviceName, 256);
            bool isSoftware = IsSoftwareDevice(props.DeviceType, name);

            if (preferSoftware && !isSoftware)
            {
                continue;
            }

            int score = props.DeviceType switch
            {
                VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU => 4000,
                VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU => 3000,
                VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU => 2000,
                VK_PHYSICAL_DEVICE_TYPE_OTHER => isSoftware ? 500 : 1000,
                VK_PHYSICAL_DEVICE_TYPE_CPU => 500,
                _ => 100
            };

            if (props.ApiVersion >= VK_API_VERSION_1_2) score += 250;
            else if (props.ApiVersion >= VK_API_VERSION_1_1) score += 200;
            if (queueHasCompute) score += 100;
            if (features.TextureCompressionBC != 0) score += 50;
            if (features.GeometryShader != 0) score += 20;
            if (features.TessellationShader != 0) score += 20;
            if (features.IndependentBlend != 0) score += 10;

            if (preferredAdapterLuid.HasValue && preferredAdapterLuid.Value != 0L)
            {
                VulkanZeroCopyInterop.QueryPhysicalDeviceIdentity(
                    inst,
                    candidate,
                    out _,
                    out _,
                    out long candidateLuid,
                    out bool candidateLuidValid);
                if (candidateLuidValid && candidateLuid == preferredAdapterLuid.Value)
                {
                    score += 10000;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                selectedDevice = candidate;
                selectedQueueFamily = (uint)bestQueue;
                selectedSupportsCompute = queueHasCompute;
                selectedProps = props;
                selectedFeatures = features;
                selectedExtensions = QueryDeviceExtensions(inst, candidate);
            }
        }

        return selectedDevice != 0;
    }

    private static HashSet<string> QueryDeviceExtensions(InstanceDispatch inst, nint physicalDevice)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        uint count = 0;
        if (inst.EnumerateDeviceExtensionProperties(physicalDevice, null, &count, null) != VK_SUCCESS || count == 0)
        {
            return result;
        }
        var exts = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* pExts = exts)
        {
            if (inst.EnumerateDeviceExtensionProperties(physicalDevice, null, &count, pExts) == VK_SUCCESS)
            {
                for (int i = 0; i < count; i++)
                {
                    result.Add(ReadFixedUtf8(pExts[i].ExtensionName, 256));
                }
            }
        }
        return result;
    }

    internal static VulkanContextCapabilities BuildCapabilities(
        InstanceDispatch inst,
        nint physicalDevice,
        VkPhysicalDeviceProperties props,
        VkPhysicalDeviceFeatures enabledFeatures,
        bool supportsComputeQueue,
        bool supportsMirrorClamp,
        bool bindless, bool counted, bool asyncCompute,
        bool partiallyBound, bool updateAfterBind, bool variableCount,
        in VkPhysicalDeviceDescriptorIndexingProperties indexingProps,
        bool hasIndexingProps,
        bool supportsShaderOutputLayer,
        VulkanZeroCopyCapabilities zeroCopyCaps,
        bool supportsMemoryBudget = false,
        VkPhysicalDeviceMemoryProperties? memoryProperties = null,
        bool supportsShaderOutputViewportIndex = false,
        bool supportsNegativeViewportHeight = true,
        bool isPortabilitySubset = false,
        bool supportsImageViewFormatSwizzle = true,
        bool supportsMutableComparisonSamplers = true,
        bool supportsPointPolygons = true,
        bool supportsImageViewFormatReinterpretation = true,
        uint minVertexInputBindingStrideAlignment = 1u)
    {
        string deviceName = ReadFixedUtf8(props.DeviceName, 256);
        bool isSoftware = IsSoftwareDevice(props.DeviceType, deviceName);
        var (architecture, isUnifiedMemory) = ClassifyMemoryArchitecture(props.DeviceType, isSoftware, memoryProperties);

        uint msaaMask = props.Limits.FramebufferColorSampleCounts & props.Limits.FramebufferDepthSampleCounts;
        int maxMsaa = 1;
        if ((msaaMask & VK_SAMPLE_COUNT_16_BIT) != 0) maxMsaa = 16;
        else if ((msaaMask & VK_SAMPLE_COUNT_8_BIT) != 0) maxMsaa = 8;
        else if ((msaaMask & VK_SAMPLE_COUNT_4_BIT) != 0) maxMsaa = 4;
        else if ((msaaMask & VK_SAMPLE_COUNT_2_BIT) != 0) maxMsaa = 2;

        bool HasOptimalFeature(uint format, uint requiredFlags)
        {
            VkFormatProperties fp = default;
            inst.GetPhysicalDeviceFormatProperties(physicalDevice, format, &fp);
            return (fp.OptimalTilingFeatures & requiredFlags) == requiredFlags;
        }

        uint maxDrawIndirectCount = enabledFeatures.MultiDrawIndirect != 0 && props.Limits.MaxDrawIndirectCount > 1
            ? props.Limits.MaxDrawIndirectCount
            : 0u;
        int maxBindlessTextures = ComputeMaxBindlessTextures(bindless, updateAfterBind, props.Limits, indexingProps, hasIndexingProps);
        bool effectiveBindless = bindless && maxBindlessTextures > 0;

        return new VulkanContextCapabilities(
            ApiMajor: (int)ApiVersionMajor(props.ApiVersion),
            ApiMinor: (int)ApiVersionMinor(props.ApiVersion),
            ApiPatch: (int)ApiVersionPatch(props.ApiVersion),
            DeviceName: deviceName,
            VendorId: props.VendorID,
            DeviceId: props.DeviceID,
            DeviceType: props.DeviceType,
            IsSoftwareRenderer: isSoftware,
            SupportsCompute: supportsComputeQueue,
            SupportsGeometryShader: enabledFeatures.GeometryShader != 0,
            SupportsTessellationShader: enabledFeatures.TessellationShader != 0,
            SupportsDepthClamp: enabledFeatures.DepthClamp != 0,
            SupportsAnisotropy: enabledFeatures.SamplerAnisotropy != 0,
            MaxAnisotropy: Math.Max(1f, props.Limits.MaxSamplerAnisotropy),
            SupportsTextureCompressionBc: enabledFeatures.TextureCompressionBC != 0,
            DrawIndirectCount: counted && maxDrawIndirectCount > 1,
            AsyncCompute: asyncCompute,
            BindlessTextures: effectiveBindless,
            MultiDrawIndirect: maxDrawIndirectCount > 1,
            DrawIndirectFirstInstance: enabledFeatures.DrawIndirectFirstInstance != 0,
            SupportsIndependentBlend: enabledFeatures.IndependentBlend != 0,
            SupportsFragmentStoresAndAtomics: enabledFeatures.FragmentStoresAndAtomics != 0,
            SupportsMirrorClampToEdge: supportsMirrorClamp,
            MaxColorAttachments: (int)Math.Max(1u, props.Limits.MaxColorAttachments),
            MaxMsaaSamples: maxMsaa,
            SupportsD24UnormS8Uint: HasOptimalFeature(VK_FORMAT_D24_UNORM_S8_UINT, VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT),
            SupportsD32SfloatS8Uint: HasOptimalFeature(VK_FORMAT_D32_SFLOAT_S8_UINT, VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT),
            SupportsD32Sfloat: HasOptimalFeature(VK_FORMAT_D32_SFLOAT, VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT),
            SupportsR5G6B5: HasOptimalFeature(VK_FORMAT_R5G6B5_UNORM_PACK16, VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT),
            SupportsB4G4R4A4: HasOptimalFeature(VK_FORMAT_B4G4R4A4_UNORM_PACK16, VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT),
            SupportsR4G4B4A4: HasOptimalFeature(VK_FORMAT_R4G4B4A4_UNORM_PACK16, VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT),
            SupportsPartiallyBoundDescriptors: effectiveBindless && partiallyBound,
            SupportsUpdateAfterBindSampledImages: effectiveBindless && updateAfterBind,
            SupportsVariableDescriptorCount: effectiveBindless && variableCount,
            MaxBindlessTextures: maxBindlessTextures,
            MaxDrawIndirectCount: maxDrawIndirectCount,
            SupportsShaderOutputLayer: supportsShaderOutputLayer,
            SupportsZeroCopyPresentation: zeroCopyCaps.IsSupported,
            ZeroCopyHandleType: zeroCopyCaps.PrimaryHandleType,
            SupportsZeroCopyExternalSemaphores: zeroCopyCaps.SupportsExternalSemaphores,
            SupportsDmaBufExport: zeroCopyCaps.SupportsDmaBufExport,
            SupportsTextureCompressionEtc2: enabledFeatures.TextureCompressionETC2 != 0,
            SupportsTextureCompressionAstcLdr: enabledFeatures.TextureCompressionASTC_LDR != 0,
            SupportsMemoryBudget: supportsMemoryBudget,
            IsUnifiedMemory: isUnifiedMemory,
            MemoryArchitecture: architecture,
            SupportsShaderOutputViewportIndex: supportsShaderOutputViewportIndex,
            MaxBoundDescriptorSets: props.Limits.MaxBoundDescriptorSets,
            SupportsNegativeViewportHeight: supportsNegativeViewportHeight,
            SupportsImageGatherExtended: enabledFeatures.ShaderImageGatherExtended != 0,
            SupportsClipDistance: enabledFeatures.ShaderClipDistance != 0,
            SupportsCullDistance: enabledFeatures.ShaderCullDistance != 0,
            SupportsSampleRateShading: enabledFeatures.SampleRateShading != 0,
            SupportsMultiViewport: enabledFeatures.MultiViewport != 0,
            SupportsDualSrcBlend: enabledFeatures.DualSrcBlend != 0,
            SupportsStorageImageReadWithoutFormat: enabledFeatures.ShaderStorageImageReadWithoutFormat != 0,
            SupportsStorageImageWriteWithoutFormat: enabledFeatures.ShaderStorageImageWriteWithoutFormat != 0,
            IsPortabilitySubset: isPortabilitySubset,
            SupportsImageViewFormatSwizzle: supportsImageViewFormatSwizzle,
            SupportsMutableComparisonSamplers: supportsMutableComparisonSamplers,
            SupportsPointPolygons: supportsPointPolygons,
            SupportsImageViewFormatReinterpretation: supportsImageViewFormatReinterpretation,
            MinVertexInputBindingStrideAlignment: Math.Max(1u, minVertexInputBindingStrideAlignment));
    }

    internal static (GpuMemoryArchitecture Architecture, bool IsUnifiedMemory) ClassifyMemoryArchitecture(
        uint deviceType,
        bool isSoftware,
        VkPhysicalDeviceMemoryProperties? memoryProperties)
    {
        if (isSoftware)
        {
            return (GpuMemoryArchitecture.Software, false);
        }

        if (deviceType == VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU)
        {
            return (GpuMemoryArchitecture.UnifiedMemory, true);
        }

        if (deviceType == VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU)
        {
            return (GpuMemoryArchitecture.Discrete, false);
        }

        if (memoryProperties is { } memProps)
        {
            bool hasPureDeviceLocalHeap = false;
            uint heapCount = Math.Min(memProps.MemoryHeapCount, 16u);
            uint typeCount = Math.Min(memProps.MemoryTypeCount, 32u);
            for (uint heapIdx = 0; heapIdx < heapCount; heapIdx++)
            {
                if ((memProps.MemoryHeaps[(int)heapIdx].Flags & VK_MEMORY_HEAP_DEVICE_LOCAL_BIT) == 0)
                {
                    continue;
                }

                bool hasHostVisibleType = false;
                for (uint typeIdx = 0; typeIdx < typeCount; typeIdx++)
                {
                    var mt = memProps.MemoryTypes[(int)typeIdx];
                    if (mt.HeapIndex == heapIdx && (mt.PropertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT) != 0)
                    {
                        hasHostVisibleType = true;
                        break;
                    }
                }

                if (!hasHostVisibleType)
                {
                    hasPureDeviceLocalHeap = true;
                    break;
                }
            }

            if (!hasPureDeviceLocalHeap && heapCount > 0)
            {
                return (GpuMemoryArchitecture.UnifiedMemory, true);
            }
        }

        return (GpuMemoryArchitecture.Discrete, false);
    }

    private static int ComputeMaxBindlessTextures(
        bool bindless,
        bool updateAfterBind,
        in VkPhysicalDeviceLimits limits,
        in VkPhysicalDeviceDescriptorIndexingProperties indexingProps,
        bool hasIndexingProps)
    {
        if (!bindless)
        {
            return 0;
        }

        uint maxSampledPerStage = updateAfterBind && hasIndexingProps && indexingProps.MaxPerStageDescriptorUpdateAfterBindSampledImages > 0
            ? indexingProps.MaxPerStageDescriptorUpdateAfterBindSampledImages
            : limits.MaxPerStageDescriptorSampledImages;
        uint maxSampledPerSet = updateAfterBind && hasIndexingProps && indexingProps.MaxDescriptorSetUpdateAfterBindSampledImages > 0
            ? indexingProps.MaxDescriptorSetUpdateAfterBindSampledImages
            : limits.MaxDescriptorSetSampledImages;
        uint maxSamplersPerStage = updateAfterBind && hasIndexingProps && indexingProps.MaxPerStageDescriptorUpdateAfterBindSamplers > 0
            ? indexingProps.MaxPerStageDescriptorUpdateAfterBindSamplers
            : limits.MaxPerStageDescriptorSamplers;
        uint maxSamplersPerSet = updateAfterBind && hasIndexingProps && indexingProps.MaxDescriptorSetUpdateAfterBindSamplers > 0
            ? indexingProps.MaxDescriptorSetUpdateAfterBindSamplers
            : limits.MaxDescriptorSetSamplers;
        uint maxResourcesPerStage = updateAfterBind && hasIndexingProps && indexingProps.MaxPerStageUpdateAfterBindResources > 0
            ? indexingProps.MaxPerStageUpdateAfterBindResources
            : limits.MaxPerStageResources;

        uint limit = Math.Min(maxResourcesPerStage,
            Math.Min(Math.Min(maxSampledPerStage, maxSampledPerSet),
                     Math.Min(maxSamplersPerStage, maxSamplersPerSet)));
        if (updateAfterBind && hasIndexingProps && indexingProps.MaxUpdateAfterBindDescriptorsInAllPools > 0)
        {
            limit = Math.Min(limit, indexingProps.MaxUpdateAfterBindDescriptorsInAllPools);
        }
        return (int)Math.Min(limit, (uint)int.MaxValue);
    }

    private static bool IsSoftwareDevice(uint deviceType, string deviceName)
    {
        if (deviceType == VK_PHYSICAL_DEVICE_TYPE_CPU)
        {
            return true;
        }
        return deviceName.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("lavapipe", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("swiftshader", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("software", StringComparison.OrdinalIgnoreCase);
    }
}
