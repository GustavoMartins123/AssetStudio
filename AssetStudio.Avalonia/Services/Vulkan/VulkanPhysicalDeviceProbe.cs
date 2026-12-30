using System;
using System.Collections.Generic;
using System.Linq;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanQueueFamilySelection(
    uint GraphicsQueueFamilyIndex,
    bool HasDedicatedComputeFamily,
    uint ComputeQueueFamilyIndex,
    bool HasSecondaryGraphicsQueue,
    bool HasDedicatedTransferFamily,
    uint TransferQueueFamilyIndex);

internal readonly record struct VulkanModernDeviceCapabilities(
    uint EffectiveApiVersion,
    uint MaxSpirVVersion,
    bool SupportsDynamicRendering,
    bool SupportsDynamicRenderingUnusedAttachments,
    bool SupportsSynchronization2,
    bool SupportsTimelineSemaphore,
    bool SupportsBufferDeviceAddress,
    bool SupportsScalarBlockLayout,
    bool SupportsDemoteToHelperInvocation,
    bool SupportsHostQueryReset,
    bool SupportsPipelineCreationCacheControl,
    bool SupportsPushDescriptor,
    uint MaxPushDescriptors,
    bool SupportsExtendedDynamicState,
    bool SupportsExtendedDynamicState2,
    bool SupportsExtendedDynamicState3,
    bool SupportsExtendedDynamicState3PolygonMode,
    bool SupportsExtendedDynamicState3DepthClampEnable,
    bool SupportsExtendedDynamicState3ColorBlendEnable,
    bool SupportsExtendedDynamicState3ColorBlendEquation,
    bool SupportsExtendedDynamicState3ColorWriteMask,
    bool SupportsExtendedDynamicState3AlphaToCoverageEnable,
    bool SupportsRobustness2NullDescriptor,
    bool SupportsCustomBorderColor,
    bool SupportsMemoryPriority,
    bool SupportsPageableDeviceLocalMemory,
    bool SupportsStorageBufferUpdateAfterBind,
    bool HasDedicatedComputeFamily,
    uint ComputeQueueFamilyIndex,
    bool HasDedicatedTransferFamily,
    uint TransferQueueFamilyIndex);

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
    uint MinVertexInputBindingStrideAlignment = 1u,
    uint EffectiveApiVersion = 0u,
    uint MaxSpirVVersion = 0x00010300u,
    bool SupportsDynamicRendering = false,
    bool SupportsDynamicRenderingUnusedAttachments = false,
    bool SupportsSynchronization2 = false,
    bool SupportsTimelineSemaphore = false,
    bool SupportsBufferDeviceAddress = false,
    bool SupportsScalarBlockLayout = false,
    bool SupportsDemoteToHelperInvocation = false,
    bool SupportsHostQueryReset = false,
    bool SupportsPipelineCreationCacheControl = false,
    bool SupportsPushDescriptor = false,
    uint MaxPushDescriptors = 0u,
    uint MaxPushConstantsSize = 128u,
    bool SupportsExtendedDynamicState = false,
    bool SupportsExtendedDynamicState2 = false,
    bool SupportsExtendedDynamicState3 = false,
    bool SupportsExtendedDynamicState3PolygonMode = false,
    bool SupportsExtendedDynamicState3DepthClampEnable = false,
    bool SupportsExtendedDynamicState3ColorBlendEnable = false,
    bool SupportsExtendedDynamicState3ColorBlendEquation = false,
    bool SupportsExtendedDynamicState3ColorWriteMask = false,
    bool SupportsExtendedDynamicState3AlphaToCoverageEnable = false,
    bool SupportsRobustness2NullDescriptor = false,
    bool SupportsCustomBorderColor = false,
    bool SupportsMemoryPriority = false,
    bool SupportsPageableDeviceLocalMemory = false,
    bool SupportsStorageBufferUpdateAfterBind = false,
    bool SupportsImageCubeArray = false,
    bool HasDedicatedComputeFamily = false,
    uint ComputeQueueFamilyIndex = 0u,
    bool HasDedicatedTransferFamily = false,
    uint TransferQueueFamilyIndex = 0u,
    bool SupportsEtc23D = false,
    bool SupportsAstcLdr3D = false)
{
    public bool SupportsDrawIndirectCount => DrawIndirectCount;
    public bool SupportsShaderClipDistance => SupportsClipDistance;
    public bool SupportsShaderCullDistance => SupportsCullDistance;
    public bool SupportsShaderImageGatherExtended => SupportsImageGatherExtended;
}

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

            if (props.ApiVersion >= VK_API_VERSION_1_4) score += 350;
            else if (props.ApiVersion >= VK_API_VERSION_1_3) score += 300;
            else if (props.ApiVersion >= VK_API_VERSION_1_2) score += 250;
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

    internal static VulkanQueueFamilySelection DiscoverQueueFamilies(
        ReadOnlySpan<VkQueueFamilyProperties> families,
        uint graphicsQueueFamilyIndex,
        bool disableAsyncCompute)
    {
        bool hasDedicatedCompute = false;
        uint computeFamily = graphicsQueueFamilyIndex;
        bool hasDedicatedTransfer = false;
        uint transferFamily = graphicsQueueFamilyIndex;

        for (uint i = 0; i < (uint)families.Length; i++)
        {
            if (i == graphicsQueueFamilyIndex || families[(int)i].QueueCount == 0)
            {
                continue;
            }
            uint flags = families[(int)i].QueueFlags;
            bool hasGraphics = (flags & VK_QUEUE_GRAPHICS_BIT) != 0;
            bool hasCompute = (flags & VK_QUEUE_COMPUTE_BIT) != 0;
            bool hasTransfer = (flags & VK_QUEUE_TRANSFER_BIT) != 0;

            if (!disableAsyncCompute && !hasDedicatedCompute && hasCompute && !hasGraphics)
            {
                hasDedicatedCompute = true;
                computeFamily = i;
            }
            else if (!hasDedicatedTransfer && hasTransfer && !hasGraphics && !hasCompute)
            {
                hasDedicatedTransfer = true;
                transferFamily = i;
            }
        }

        bool hasSecondaryGraphics = !disableAsyncCompute
            && graphicsQueueFamilyIndex < (uint)families.Length
            && families[(int)graphicsQueueFamilyIndex].QueueCount >= 2;

        return new VulkanQueueFamilySelection(
            GraphicsQueueFamilyIndex: graphicsQueueFamilyIndex,
            HasDedicatedComputeFamily: hasDedicatedCompute,
            ComputeQueueFamilyIndex: computeFamily,
            HasSecondaryGraphicsQueue: hasSecondaryGraphics,
            HasDedicatedTransferFamily: hasDedicatedTransfer,
            TransferQueueFamilyIndex: transferFamily);
    }

    internal static uint ResolveMaxSpirVVersion(uint effectiveApiVersion)
    {
        if (effectiveApiVersion >= VK_API_VERSION_1_3) return 0x00010600u;
        if (effectiveApiVersion >= VK_API_VERSION_1_2) return 0x00010500u;
        if (effectiveApiVersion >= VK_API_VERSION_1_1) return 0x00010300u;
        return 0x00010000u;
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
        uint minVertexInputBindingStrideAlignment = 1u,
        in VulkanModernDeviceCapabilities modern = default)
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

        bool Supports3DSampledFormat(uint format)
        {
            VkImageFormatProperties imgProps = default;
            int res = inst.GetPhysicalDeviceImageFormatProperties(
                physicalDevice,
                format,
                VK_IMAGE_TYPE_3D,
                VK_IMAGE_TILING_OPTIMAL,
                VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,
                0u,
                &imgProps);
            return res == VK_SUCCESS && imgProps.MaxExtent.Depth >= 1;
        }

        const uint compressedSampleFlags = VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT | VK_FORMAT_FEATURE_TRANSFER_DST_BIT;
        bool supportsEtc2 = enabledFeatures.TextureCompressionETC2 != 0
            && HasOptimalFeature(VK_FORMAT_ETC2_R8G8B8A8_UNORM_BLOCK, compressedSampleFlags)
            && HasOptimalFeature(VK_FORMAT_EAC_R11_UNORM_BLOCK, compressedSampleFlags);
        bool supportsAstcLdr = enabledFeatures.TextureCompressionASTC_LDR != 0
            && HasOptimalFeature(VK_FORMAT_ASTC_4x4_UNORM_BLOCK, compressedSampleFlags);
        bool supportsEtc23D = supportsEtc2
            && Supports3DSampledFormat(VK_FORMAT_ETC2_R8G8B8A8_UNORM_BLOCK)
            && Supports3DSampledFormat(VK_FORMAT_EAC_R11_UNORM_BLOCK);
        bool supportsAstcLdr3D = supportsAstcLdr
            && Supports3DSampledFormat(VK_FORMAT_ASTC_4x4_UNORM_BLOCK);

        uint effectiveApiVersion = modern.EffectiveApiVersion != 0u ? modern.EffectiveApiVersion : props.ApiVersion;
        uint maxSpirVVersion = modern.MaxSpirVVersion != 0u ? modern.MaxSpirVVersion : ResolveMaxSpirVVersion(effectiveApiVersion);

        uint maxDrawIndirectCount = enabledFeatures.MultiDrawIndirect != 0 && props.Limits.MaxDrawIndirectCount > 1
            ? props.Limits.MaxDrawIndirectCount
            : 0u;
        int maxBindlessTextures = ComputeMaxBindlessTextures(bindless, updateAfterBind, props.Limits, indexingProps, hasIndexingProps);
        bool effectiveBindless = bindless && maxBindlessTextures > 0;

        return new VulkanContextCapabilities(
            ApiMajor: (int)ApiVersionMajor(effectiveApiVersion),
            ApiMinor: (int)ApiVersionMinor(effectiveApiVersion),
            ApiPatch: (int)ApiVersionPatch(effectiveApiVersion),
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
            SupportsTextureCompressionEtc2: supportsEtc2,
            SupportsTextureCompressionAstcLdr: supportsAstcLdr,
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
            MinVertexInputBindingStrideAlignment: Math.Max(1u, minVertexInputBindingStrideAlignment),
            EffectiveApiVersion: effectiveApiVersion,
            MaxSpirVVersion: maxSpirVVersion,
            SupportsDynamicRendering: modern.SupportsDynamicRendering,
            SupportsDynamicRenderingUnusedAttachments: modern.SupportsDynamicRenderingUnusedAttachments,
            SupportsSynchronization2: modern.SupportsSynchronization2,
            SupportsTimelineSemaphore: modern.SupportsTimelineSemaphore,
            SupportsBufferDeviceAddress: modern.SupportsBufferDeviceAddress,
            SupportsScalarBlockLayout: modern.SupportsScalarBlockLayout,
            SupportsDemoteToHelperInvocation: modern.SupportsDemoteToHelperInvocation,
            SupportsHostQueryReset: modern.SupportsHostQueryReset,
            SupportsPipelineCreationCacheControl: modern.SupportsPipelineCreationCacheControl,
            SupportsPushDescriptor: modern.SupportsPushDescriptor,
            MaxPushDescriptors: modern.MaxPushDescriptors,
            MaxPushConstantsSize: props.Limits.MaxPushConstantsSize,
            SupportsExtendedDynamicState: modern.SupportsExtendedDynamicState,
            SupportsExtendedDynamicState2: modern.SupportsExtendedDynamicState2,
            SupportsExtendedDynamicState3: modern.SupportsExtendedDynamicState3,
            SupportsExtendedDynamicState3PolygonMode: modern.SupportsExtendedDynamicState3PolygonMode,
            SupportsExtendedDynamicState3DepthClampEnable: modern.SupportsExtendedDynamicState3DepthClampEnable,
            SupportsExtendedDynamicState3ColorBlendEnable: modern.SupportsExtendedDynamicState3ColorBlendEnable,
            SupportsExtendedDynamicState3ColorBlendEquation: modern.SupportsExtendedDynamicState3ColorBlendEquation,
            SupportsExtendedDynamicState3ColorWriteMask: modern.SupportsExtendedDynamicState3ColorWriteMask,
            SupportsExtendedDynamicState3AlphaToCoverageEnable: modern.SupportsExtendedDynamicState3AlphaToCoverageEnable,
            SupportsRobustness2NullDescriptor: modern.SupportsRobustness2NullDescriptor,
            SupportsCustomBorderColor: modern.SupportsCustomBorderColor,
            SupportsMemoryPriority: modern.SupportsMemoryPriority,
            SupportsPageableDeviceLocalMemory: modern.SupportsPageableDeviceLocalMemory,
            SupportsStorageBufferUpdateAfterBind: modern.SupportsStorageBufferUpdateAfterBind,
            SupportsImageCubeArray: enabledFeatures.ImageCubeArray != 0,
            HasDedicatedComputeFamily: modern.HasDedicatedComputeFamily,
            ComputeQueueFamilyIndex: modern.ComputeQueueFamilyIndex,
            HasDedicatedTransferFamily: modern.HasDedicatedTransferFamily,
            TransferQueueFamilyIndex: modern.TransferQueueFamilyIndex,
            SupportsEtc23D: supportsEtc23D,
            SupportsAstcLdr3D: supportsAstcLdr3D);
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
