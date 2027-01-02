using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal readonly record struct VulkanContextOptions(
    bool? ForceSoftware = null,
    bool DisableMultiDrawIndirect = false,
    bool DisableDrawIndirectCount = false,
    bool DisableBindlessTextures = false,
    bool DisablePartiallyBoundDescriptors = false,
    bool DisableUpdateAfterBindDescriptors = false,
    bool DisableAsyncCompute = false,
    bool DisableDrawIndirectFirstInstance = false,
    bool DisableZeroCopyPresentation = false,
    long? PreferredAdapterLuid = null,
    string? PipelineCacheDirectory = null,
    IShaderArtifactShareHub? ArtifactShareHub = null)
{
    internal int? FrameContexts { get; init; }
    internal bool AsyncCulling { get; init; }
    internal bool UseClassicRenderPasses { get; init; }
}

/// <summary>Selects the adapter, negotiates Vulkan 1.4 down to 1.1, enables verified features/queues, and transfers handles to the context.</summary>
internal static unsafe class VulkanDeviceFactory
{
    internal static VulkanContext Create(VulkanContextOptions options)
    {
        int slotCount = options.FrameContexts ?? VulkanContext.CommandRingSlots;
        if (slotCount <= 0) throw new ArgumentOutOfRangeException(nameof(options.FrameContexts));
        bool preferSoftware = options.ForceSoftware ?? IsEnvEnabled(VulkanContext.ForceSoftwareEnvVar);

        if (!TryLoadLoader(out var getInstanceProcAddr, out string? loadError))
        {
            throw new PlatformNotSupportedException(loadError ?? "Vulkan loader is not available on this host.");
        }

        var enumerateInstanceVersion = (delegate* unmanaged<uint*, int>)GetInstanceProc(getInstanceProcAddr, 0, "vkEnumerateInstanceVersion");
        var enumerateInstanceExt = (delegate* unmanaged<byte*, uint*, VkExtensionProperties*, int>)GetInstanceProc(getInstanceProcAddr, 0, "vkEnumerateInstanceExtensionProperties");
        var createInstance = (delegate* unmanaged<VkInstanceCreateInfo*, void*, nint*, int>)GetInstanceProc(getInstanceProcAddr, 0, "vkCreateInstance");
        if (createInstance == null)
        {
            throw new PlatformNotSupportedException("Vulkan loader does not expose vkCreateInstance.");
        }

        uint instanceVersion = VK_API_VERSION_1_0;
        if (enumerateInstanceVersion != null)
        {
            uint queried = 0;
            if (enumerateInstanceVersion(&queried) == VK_SUCCESS && queried != 0)
            {
                instanceVersion = queried;
            }
        }

        uint targetApiVersion = instanceVersion >= VK_API_VERSION_1_4
            ? VK_API_VERSION_1_4
            : instanceVersion >= VK_API_VERSION_1_3
                ? VK_API_VERSION_1_3
                : instanceVersion >= VK_API_VERSION_1_2
                    ? VK_API_VERSION_1_2
                    : instanceVersion >= VK_API_VERSION_1_1
                        ? VK_API_VERSION_1_1
                        : VK_API_VERSION_1_0;

        bool hasPortabilityEnumeration = false;
        bool hasGetPhysicalDeviceProps2Ext = false;
        bool hasExtMemCapsExt = false;
        bool hasExtSemCapsExt = false;
        if (enumerateInstanceExt != null)
        {
            uint extCount = 0;
            if (enumerateInstanceExt(null, &extCount, null) == VK_SUCCESS && extCount > 0)
            {
                var exts = new VkExtensionProperties[extCount];
                fixed (VkExtensionProperties* pExts = exts)
                {
                    if (enumerateInstanceExt(null, &extCount, pExts) == VK_SUCCESS)
                    {
                        for (int i = 0; i < extCount; i++)
                        {
                            string extName = ReadFixedUtf8(pExts[i].ExtensionName, 256);
                            if (extName.Equals(VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasPortabilityEnumeration = true;
                            }
                            else if (extName.Equals(VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasGetPhysicalDeviceProps2Ext = true;
                            }
                            else if (extName.Equals(VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasExtMemCapsExt = true;
                            }
                            else if (extName.Equals(VK_KHR_EXTERNAL_SEMAPHORE_CAPABILITIES_EXTENSION_NAME, StringComparison.Ordinal))
                            {
                                hasExtSemCapsExt = true;
                            }
                        }
                    }
                }
            }
        }

        nint instance = 0;
        InstanceDispatch? inst = null;
        nint device = 0;
        DeviceDispatch? dev = null;
        ulong commandPool = 0;
        var slotCommandPools = new ulong[slotCount];
        var slotCommandBuffers = new nint[slotCount];
        var transferCommandPools = new ulong[slotCount];
        var transferCommandBuffers = new nint[slotCount];
        ulong asyncComputeCommandPool = 0;
        var submitFences = new ulong[slotCount];
        ulong pipelineCache = 0;
        PersistentShaderDiskCache? pipelineDiskCache = null;
        IShaderArtifactShareHub? pipelineDiskHub = null;
        bool ownsPipelineDiskCache = false;
        var stringAllocs = new List<nint>(32);

        try
        {
            byte* appName = AllocAsciiString("AssetStudio", stringAllocs);
            byte* engineName = AllocAsciiString("AssetStudio.VulkanRHI", stringAllocs);
            var appInfo = new VkApplicationInfo
            {
                SType = VK_STRUCTURE_TYPE_APPLICATION_INFO,
                PApplicationName = appName,
                ApplicationVersion = MakeApiVersion(0, 1, 0, 0),
                PEngineName = engineName,
                EngineVersion = MakeApiVersion(0, 1, 0, 0),
                ApiVersion = targetApiVersion
            };

            var instExtList = new List<string>(4);
            if (hasPortabilityEnumeration) instExtList.Add(VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME);
            if (targetApiVersion < VK_API_VERSION_1_1)
            {
                if (hasGetPhysicalDeviceProps2Ext) instExtList.Add(VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME);
                if (hasExtMemCapsExt) instExtList.Add(VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME);
                if (hasExtSemCapsExt) instExtList.Add(VK_KHR_EXTERNAL_SEMAPHORE_CAPABILITIES_EXTENSION_NAME);
            }
            byte** enabledInstExts = null;
            if (instExtList.Count > 0)
            {
                nint instExtArrayMem = Marshal.AllocHGlobal(checked(instExtList.Count * sizeof(nint)));
                stringAllocs.Add(instExtArrayMem);
                enabledInstExts = (byte**)instExtArrayMem;
                for (int i = 0; i < instExtList.Count; i++)
                {
                    enabledInstExts[i] = AllocAsciiString(instExtList[i], stringAllocs);
                }
            }

            var instCreate = new VkInstanceCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
                Flags = hasPortabilityEnumeration ? VK_INSTANCE_CREATE_ENUMERATE_PORTABILITY_BIT_KHR : 0u,
                PApplicationInfo = &appInfo,
                EnabledExtensionCount = (uint)instExtList.Count,
                PpEnabledExtensionNames = enabledInstExts
            };

            int instRes = createInstance(&instCreate, null, &instance);
            if (instRes != VK_SUCCESS || instance == 0)
            {
                throw new PlatformNotSupportedException($"vkCreateInstance failed with {FormatResult(instRes)} ({instRes}).");
            }

            inst = new InstanceDispatch(getInstanceProcAddr, instance);

            uint deviceCount = 0;
            CheckResult(inst.EnumeratePhysicalDevices(instance, &deviceCount, null), "vkEnumeratePhysicalDevices(count)");
            if (deviceCount == 0)
            {
                throw new PlatformNotSupportedException("No Vulkan physical devices were reported by the Vulkan loader.");
            }

            var physicalDevices = new nint[deviceCount];
            fixed (nint* pDevices = physicalDevices)
            {
                CheckResult(inst.EnumeratePhysicalDevices(instance, &deviceCount, pDevices), "vkEnumeratePhysicalDevices");
            }

            if (!VulkanPhysicalDeviceProbe.TrySelectPhysicalDevice(
                    inst,
                    physicalDevices,
                    preferSoftware,
                    options.PreferredAdapterLuid,
                    out nint physicalDevice,
                    out uint queueFamilyIndex,
                    out bool supportsComputeQueue,
                    out VkPhysicalDeviceProperties selectedProps,
                    out VkPhysicalDeviceFeatures supportedFeatures,
                    out HashSet<string> deviceExtensions))
            {
                string mode = preferSoftware ? "software (CPU)" : "graphics-capable";
                throw new PlatformNotSupportedException($"No suitable {mode} Vulkan physical device was found.");
            }

            uint targetMinorCap = MakeApiVersion(0, ApiVersionMajor(targetApiVersion), ApiVersionMinor(targetApiVersion), 0xFFFu);
            uint effectiveApiVersion = Math.Min(selectedProps.ApiVersion, targetMinorCap);
            bool supportsVulkan12 = effectiveApiVersion >= VK_API_VERSION_1_2;
            bool supportsVulkan13 = effectiveApiVersion >= VK_API_VERSION_1_3;
            bool supportsVulkan14 = effectiveApiVersion >= VK_API_VERSION_1_4;

            var enabledFeatures = new VkPhysicalDeviceFeatures
            {
                FullDrawIndexUint32 = supportedFeatures.FullDrawIndexUint32,
                ImageCubeArray = supportedFeatures.ImageCubeArray,
                MultiDrawIndirect = options.DisableMultiDrawIndirect ? 0u : supportedFeatures.MultiDrawIndirect,
                DrawIndirectFirstInstance = options.DisableDrawIndirectFirstInstance ? 0u : supportedFeatures.DrawIndirectFirstInstance,
                ShaderSampledImageArrayDynamicIndexing = options.DisableBindlessTextures ? 0u : supportedFeatures.ShaderSampledImageArrayDynamicIndexing,
                IndependentBlend = supportedFeatures.IndependentBlend,
                GeometryShader = supportedFeatures.GeometryShader,
                TessellationShader = supportedFeatures.TessellationShader,
                SampleRateShading = supportedFeatures.SampleRateShading,
                DualSrcBlend = supportedFeatures.DualSrcBlend,
                DepthClamp = supportedFeatures.DepthClamp,
                FillModeNonSolid = supportedFeatures.FillModeNonSolid,
                MultiViewport = supportedFeatures.MultiViewport,
                SamplerAnisotropy = supportedFeatures.SamplerAnisotropy,
                TextureCompressionETC2 = supportedFeatures.TextureCompressionETC2,
                TextureCompressionASTC_LDR = supportedFeatures.TextureCompressionASTC_LDR,
                TextureCompressionBC = supportedFeatures.TextureCompressionBC,
                VertexPipelineStoresAndAtomics = supportedFeatures.VertexPipelineStoresAndAtomics,
                FragmentStoresAndAtomics = supportedFeatures.FragmentStoresAndAtomics,
                ShaderImageGatherExtended = supportedFeatures.ShaderImageGatherExtended,
                ShaderStorageImageExtendedFormats = supportedFeatures.ShaderStorageImageExtendedFormats,
                ShaderStorageImageReadWithoutFormat = supportedFeatures.ShaderStorageImageReadWithoutFormat,
                ShaderStorageImageWriteWithoutFormat = supportedFeatures.ShaderStorageImageWriteWithoutFormat,
                ShaderClipDistance = supportedFeatures.ShaderClipDistance,
                ShaderCullDistance = supportedFeatures.ShaderCullDistance,
                ShaderInt64 = supportedFeatures.ShaderInt64
            };

            var enabledDeviceExts = new List<string>(24);
            void AddDevExtIfPresent(string extName)
            {
                if (deviceExtensions.Contains(extName) && !enabledDeviceExts.Contains(extName))
                {
                    enabledDeviceExts.Add(extName);
                }
            }

            bool hasPortabilitySubset = deviceExtensions.Contains(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME);
            if (hasPortabilitySubset)
            {
                enabledDeviceExts.Add(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME);
            }
            bool hasMaintenance1 = deviceExtensions.Contains(VK_KHR_MAINTENANCE_1_EXTENSION_NAME);
            if (effectiveApiVersion < VK_API_VERSION_1_1 && hasMaintenance1)
            {
                enabledDeviceExts.Add(VK_KHR_MAINTENANCE_1_EXTENSION_NAME);
            }
            bool supportsNegativeViewportHeight = effectiveApiVersion >= VK_API_VERSION_1_1 || hasMaintenance1;
            bool supportsMemoryBudget = false;
            if (deviceExtensions.Contains(VK_EXT_MEMORY_BUDGET_EXTENSION_NAME) && inst.GetPhysicalDeviceMemoryProperties2 != null)
            {
                enabledDeviceExts.Add(VK_EXT_MEMORY_BUDGET_EXTENSION_NAME);
                supportsMemoryBudget = true;
            }

            uint familyCount = 0;
            inst.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, null);
            var families = new VkQueueFamilyProperties[familyCount];
            fixed (VkQueueFamilyProperties* props = families)
                inst.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, props);

            var queueSel = VulkanPhysicalDeviceProbe.DiscoverQueueFamilies(families, queueFamilyIndex, options.DisableAsyncCompute);
            bool asyncCompute = !options.DisableAsyncCompute && (queueSel.HasDedicatedComputeFamily || (supportsComputeQueue && queueSel.HasSecondaryGraphicsQueue));
            uint graphicsQueueCount = queueSel.HasSecondaryGraphicsQueue ? 2u : 1u;

            float* graphicsPriorities = stackalloc float[2] { 1.0f, 0.75f };
            float* computePriority = stackalloc float[1] { 1.0f };
            float* transferPriority = stackalloc float[1] { 0.5f };
            VkDeviceQueueCreateInfo* queueInfos = stackalloc VkDeviceQueueCreateInfo[3];
            uint queueInfoCount = 0;
            queueInfos[queueInfoCount++] = new VkDeviceQueueCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                QueueFamilyIndex = queueFamilyIndex,
                QueueCount = graphicsQueueCount,
                PQueuePriorities = graphicsPriorities
            };
            if (queueSel.HasDedicatedComputeFamily)
            {
                queueInfos[queueInfoCount++] = new VkDeviceQueueCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                    QueueFamilyIndex = queueSel.ComputeQueueFamilyIndex,
                    QueueCount = 1u,
                    PQueuePriorities = computePriority
                };
            }
            if (queueSel.HasDedicatedTransferFamily)
            {
                queueInfos[queueInfoCount++] = new VkDeviceQueueCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                    QueueFamilyIndex = queueSel.TransferQueueFamilyIndex,
                    QueueCount = 1u,
                    PQueuePriorities = transferPriority
                };
            }

            var indexing12 = new VkPhysicalDeviceVulkan12Features { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES };
            var features13 = new VkPhysicalDeviceVulkan13Features { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES };
            var features14 = new VkPhysicalDeviceVulkan14Features { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_4_FEATURES };
            var indexingExt = new VkPhysicalDeviceDescriptorIndexingFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_FEATURES };
            var timelineExt = new VkPhysicalDeviceTimelineSemaphoreFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES };
            var bdaExt = new VkPhysicalDeviceBufferDeviceAddressFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_BUFFER_DEVICE_ADDRESS_FEATURES };
            var scalarExt = new VkPhysicalDeviceScalarBlockLayoutFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SCALAR_BLOCK_LAYOUT_FEATURES };
            var hostQueryResetExt = new VkPhysicalDeviceHostQueryResetFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_HOST_QUERY_RESET_FEATURES };
            var dynamicRenderingExt = new VkPhysicalDeviceDynamicRenderingFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES };
            var sync2Ext = new VkPhysicalDeviceSynchronization2Features { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES };
            var demoteExt = new VkPhysicalDeviceShaderDemoteToHelperInvocationFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_DEMOTE_TO_HELPER_INVOCATION_FEATURES };
            var pcccExt = new VkPhysicalDevicePipelineCreationCacheControlFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PIPELINE_CREATION_CACHE_CONTROL_FEATURES };
            var eds1Ext = new VkPhysicalDeviceExtendedDynamicStateFeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_FEATURES_EXT };
            var eds2Ext = new VkPhysicalDeviceExtendedDynamicState2FeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_2_FEATURES_EXT };
            var eds3Ext = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_3_FEATURES_EXT };
            var robustness2Ext = new VkPhysicalDeviceRobustness2FeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ROBUSTNESS_2_FEATURES_EXT };
            var customBorderExt = new VkPhysicalDeviceCustomBorderColorFeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_CUSTOM_BORDER_COLOR_FEATURES_EXT };
            var memPriorityExt = new VkPhysicalDeviceMemoryPriorityFeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PRIORITY_FEATURES_EXT };
            var pageableMemExt = new VkPhysicalDevicePageableDeviceLocalMemoryFeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PAGEABLE_DEVICE_LOCAL_MEMORY_FEATURES_EXT };
            var unusedAttachExt = new VkPhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesEXT { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_FEATURES_EXT };

            var indexingProps = new VkPhysicalDeviceDescriptorIndexingProperties { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_PROPERTIES };
            var pushDescProps = new VkPhysicalDevicePushDescriptorProperties { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PUSH_DESCRIPTOR_PROPERTIES };
            var portabilityFeatures = new VkPhysicalDevicePortabilitySubsetFeaturesKHR { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PORTABILITY_SUBSET_FEATURES_KHR };
            var portabilityProps = new VkPhysicalDevicePortabilitySubsetPropertiesKHR { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PORTABILITY_SUBSET_PROPERTIES_KHR };

            bool hasIndexingProps = false;
            bool supportsImageViewFormatSwizzle = !hasPortabilitySubset;
            bool supportsMutableComparisonSamplers = !hasPortabilitySubset;
            bool supportsPointPolygons = !hasPortabilitySubset;
            bool supportsImageViewFormatReinterpretation = !hasPortabilitySubset;
            uint minVertexInputBindingStrideAlignment = 1u;

            bool supportsMirrorClamp = false;
            bool bindless = false;
            bool partiallyBound = false;
            bool updateAfterBind = false;
            bool storageBufferUpdateAfterBind = false;
            bool variableCount = false;
            bool counted = false;
            bool shaderOutputLayer = false;
            bool shaderOutputViewportIndex = false;
            bool supportsScalarBlockLayout = false;
            bool supportsHostQueryReset = false;
            bool supportsTimelineSemaphore = false;
            bool supportsBufferDeviceAddress = false;
            bool supportsDynamicRendering = false;
            bool supportsDynamicRenderingUnusedAttachments = false;
            bool supportsSynchronization2 = false;
            bool supportsDemoteToHelperInvocation = false;
            bool supportsPipelineCreationCacheControl = false;
            bool supportsPushDescriptor = false;
            uint maxPushDescriptors = 0u;
            bool supportsEds1 = false;
            bool supportsEds2 = false;
            bool supportsEds3 = false;
            bool supportsEds3PolygonMode = false;
            bool supportsEds3DepthClamp = false;
            bool supportsEds3ColorBlendEnable = false;
            bool supportsEds3ColorBlendEquation = false;
            bool supportsEds3ColorWriteMask = false;
            bool supportsEds3AlphaToCoverage = false;
            bool supportsRobustness2NullDescriptor = false;
            bool supportsCustomBorderColor = false;
            bool supportsMemoryPriority = false;
            bool supportsPageableDeviceLocalMemory = false;

            void* deviceCreatePNext = null;
            static void ChainFeature(void* featureStruct, void** pNextField, ref void* head)
            {
                *pNextField = head;
                head = featureStruct;
            }

            bool hasDescriptorIndexingExt = deviceExtensions.Contains(VK_EXT_DESCRIPTOR_INDEXING_EXTENSION_NAME);
            bool hasDrawIndirectCountExt = deviceExtensions.Contains(VK_KHR_DRAW_INDIRECT_COUNT_EXTENSION_NAME);
            bool hasViewportIndexLayerExt = deviceExtensions.Contains(VK_EXT_SHADER_VIEWPORT_INDEX_LAYER_EXTENSION_NAME);
            bool hasPushDescriptorExt = deviceExtensions.Contains(VK_KHR_PUSH_DESCRIPTOR_EXTENSION_NAME);

            if (inst.GetPhysicalDeviceProperties2 != null)
            {
                void* propsNext = null;
                if (supportsVulkan12 || hasDescriptorIndexingExt)
                {
                    indexingProps.PNext = propsNext;
                    propsNext = &indexingProps;
                    hasIndexingProps = true;
                }
                if (supportsVulkan14 || hasPushDescriptorExt)
                {
                    pushDescProps.PNext = propsNext;
                    propsNext = &pushDescProps;
                }
                if (hasPortabilitySubset)
                {
                    portabilityProps.PNext = propsNext;
                    propsNext = &portabilityProps;
                }
                if (propsNext != null)
                {
                    var props2 = new VkPhysicalDeviceProperties2
                    {
                        SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                        PNext = propsNext
                    };
                    inst.GetPhysicalDeviceProperties2(physicalDevice, &props2);
                    if (hasPortabilitySubset)
                    {
                        minVertexInputBindingStrideAlignment = Math.Max(1u, portabilityProps.MinVertexInputBindingStrideAlignment);
                    }
                }
            }

            if (supportsVulkan12)
            {
                if (inst.GetPhysicalDeviceFeatures2 == null)
                    throw new InvalidOperationException("Vulkan 1.2 did not expose vkGetPhysicalDeviceFeatures2.");

                void* queryNext = &indexing12;
                if (supportsVulkan13)
                {
                    features13.PNext = queryNext;
                    queryNext = &features13;
                }
                if (supportsVulkan14)
                {
                    features14.PNext = queryNext;
                    queryNext = &features14;
                }

                var query = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = queryNext };
                inst.GetPhysicalDeviceFeatures2(physicalDevice, &query);

                counted = !options.DisableDrawIndirectCount &&
                    indexing12.DrawIndirectCount != 0 &&
                    enabledFeatures.MultiDrawIndirect != 0 &&
                    selectedProps.Limits.MaxDrawIndirectCount > 1;
                bindless = !options.DisableBindlessTextures &&
                    enabledFeatures.ShaderSampledImageArrayDynamicIndexing != 0 &&
                    indexing12.SampledImageNonUniform != 0 &&
                    indexing12.RuntimeDescriptorArray != 0;
                partiallyBound = bindless && !options.DisablePartiallyBoundDescriptors && indexing12.PartiallyBound != 0;
                updateAfterBind = bindless && !options.DisableUpdateAfterBindDescriptors && indexing12.SampledImageUpdate != 0;
                storageBufferUpdateAfterBind = bindless && !options.DisableUpdateAfterBindDescriptors && indexing12.StorageBufferUpdate != 0;
                variableCount = bindless && indexing12.VariableCount != 0;
                bool updateUnused = bindless && indexing12.UpdateUnused != 0;
                bool mirrorClamp12 = indexing12.SamplerMirrorClampToEdge != 0;
                shaderOutputLayer = indexing12.ShaderOutputLayer != 0;
                shaderOutputViewportIndex = indexing12.ShaderOutputViewportIndex != 0;
                supportsScalarBlockLayout = indexing12.ScalarBlockLayout != 0;
                supportsHostQueryReset = indexing12.HostQueryReset != 0;
                supportsTimelineSemaphore = indexing12.TimelineSemaphore != 0;
                supportsBufferDeviceAddress = indexing12.BufferDeviceAddress != 0;

                if (bindless || counted || mirrorClamp12 || shaderOutputLayer || shaderOutputViewportIndex ||
                    supportsScalarBlockLayout || supportsHostQueryReset || supportsTimelineSemaphore || supportsBufferDeviceAddress)
                {
                    indexing12 = new VkPhysicalDeviceVulkan12Features
                    {
                        SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES,
                        SamplerMirrorClampToEdge = mirrorClamp12 ? 1u : 0u,
                        DrawIndirectCount = counted ? 1u : 0u,
                        DescriptorIndexing = bindless && indexing12.DescriptorIndexing != 0 ? 1u : 0u,
                        SampledImageNonUniform = bindless ? 1u : 0u,
                        StorageBufferNonUniform = bindless && indexing12.StorageBufferNonUniform != 0 ? 1u : 0u,
                        RuntimeDescriptorArray = bindless ? 1u : 0u,
                        PartiallyBound = partiallyBound ? 1u : 0u,
                        SampledImageUpdate = updateAfterBind ? 1u : 0u,
                        StorageBufferUpdate = storageBufferUpdateAfterBind ? 1u : 0u,
                        VariableCount = variableCount ? 1u : 0u,
                        UpdateUnused = updateUnused ? 1u : 0u,
                        ScalarBlockLayout = supportsScalarBlockLayout ? 1u : 0u,
                        HostQueryReset = supportsHostQueryReset ? 1u : 0u,
                        TimelineSemaphore = supportsTimelineSemaphore ? 1u : 0u,
                        BufferDeviceAddress = supportsBufferDeviceAddress ? 1u : 0u,
                        ShaderOutputViewportIndex = shaderOutputViewportIndex ? 1u : 0u,
                        ShaderOutputLayer = shaderOutputLayer ? 1u : 0u
                    };
                    ChainFeature(&indexing12, &indexing12.PNext, ref deviceCreatePNext);
                    supportsMirrorClamp = mirrorClamp12;
                }

                if (supportsVulkan13)
                {
                    supportsDynamicRendering = features13.DynamicRendering != 0;
                    supportsSynchronization2 = features13.Synchronization2 != 0;
                    supportsDemoteToHelperInvocation = features13.ShaderDemoteToHelperInvocation != 0;
                    supportsPipelineCreationCacheControl = features13.PipelineCreationCacheControl != 0;
                    bool maintenance4 = features13.Maintenance4 != 0;
                    supportsEds1 = true;
                    supportsEds2 = true;

                    if (supportsDynamicRendering || supportsSynchronization2 || supportsDemoteToHelperInvocation ||
                        supportsPipelineCreationCacheControl || maintenance4)
                    {
                        features13 = new VkPhysicalDeviceVulkan13Features
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES,
                            DynamicRendering = supportsDynamicRendering ? 1u : 0u,
                            Synchronization2 = supportsSynchronization2 ? 1u : 0u,
                            ShaderDemoteToHelperInvocation = supportsDemoteToHelperInvocation ? 1u : 0u,
                            PipelineCreationCacheControl = supportsPipelineCreationCacheControl ? 1u : 0u,
                            Maintenance4 = maintenance4 ? 1u : 0u
                        };
                        ChainFeature(&features13, &features13.PNext, ref deviceCreatePNext);
                    }
                }

                if (supportsVulkan14)
                {
                    supportsPushDescriptor = features14.PushDescriptor != 0 && pushDescProps.MaxPushDescriptors > 0;
                    bool dynamicRenderingLocalRead = features14.DynamicRenderingLocalRead != 0;
                    bool maintenance5 = features14.Maintenance5 != 0;
                    bool maintenance6 = features14.Maintenance6 != 0;
                    if (supportsPushDescriptor)
                    {
                        maxPushDescriptors = pushDescProps.MaxPushDescriptors;
                    }
                    if (supportsPushDescriptor || dynamicRenderingLocalRead || maintenance5 || maintenance6)
                    {
                        features14 = new VkPhysicalDeviceVulkan14Features
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_4_FEATURES,
                            PushDescriptor = supportsPushDescriptor ? 1u : 0u,
                            DynamicRenderingLocalRead = dynamicRenderingLocalRead ? 1u : 0u,
                            Maintenance5 = maintenance5 ? 1u : 0u,
                            Maintenance6 = maintenance6 ? 1u : 0u
                        };
                        ChainFeature(&features14, &features14.PNext, ref deviceCreatePNext);
                    }
                }
            }
            else
            {
                if (deviceExtensions.Contains(VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME))
                {
                    AddDevExtIfPresent(VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME);
                    supportsMirrorClamp = true;
                }
                if (hasViewportIndexLayerExt)
                {
                    AddDevExtIfPresent(VK_EXT_SHADER_VIEWPORT_INDEX_LAYER_EXTENSION_NAME);
                    shaderOutputLayer = true;
                    shaderOutputViewportIndex = true;
                }
                if (!options.DisableDrawIndirectCount && hasDrawIndirectCountExt &&
                    enabledFeatures.MultiDrawIndirect != 0 && selectedProps.Limits.MaxDrawIndirectCount > 1)
                {
                    AddDevExtIfPresent(VK_KHR_DRAW_INDIRECT_COUNT_EXTENSION_NAME);
                    counted = true;
                }
                if (effectiveApiVersion < VK_API_VERSION_1_1)
                {
                    AddDevExtIfPresent(VK_KHR_DESCRIPTOR_UPDATE_TEMPLATE_EXTENSION_NAME);
                }

                if (inst.GetPhysicalDeviceFeatures2 != null)
                {
                    if (!options.DisableBindlessTextures && hasDescriptorIndexingExt)
                    {
                        var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &indexingExt };
                        inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                        bindless = enabledFeatures.ShaderSampledImageArrayDynamicIndexing != 0 &&
                            indexingExt.ShaderSampledImageArrayNonUniformIndexing != 0 &&
                            indexingExt.RuntimeDescriptorArray != 0;
                        if (bindless)
                        {
                            partiallyBound = !options.DisablePartiallyBoundDescriptors && indexingExt.DescriptorBindingPartiallyBound != 0;
                            updateAfterBind = !options.DisableUpdateAfterBindDescriptors && indexingExt.DescriptorBindingSampledImageUpdateAfterBind != 0;
                            storageBufferUpdateAfterBind = !options.DisableUpdateAfterBindDescriptors && indexingExt.DescriptorBindingStorageBufferUpdateAfterBind != 0;
                            variableCount = indexingExt.DescriptorBindingVariableDescriptorCount != 0;
                            bool updateUnused = indexingExt.DescriptorBindingUpdateUnusedWhilePending != 0;
                            AddDevExtIfPresent(VK_KHR_MAINTENANCE_3_EXTENSION_NAME);
                            AddDevExtIfPresent(VK_EXT_DESCRIPTOR_INDEXING_EXTENSION_NAME);
                            indexingExt = new VkPhysicalDeviceDescriptorIndexingFeatures
                            {
                                SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_FEATURES,
                                ShaderSampledImageArrayNonUniformIndexing = 1u,
                                ShaderStorageBufferArrayNonUniformIndexing = indexingExt.ShaderStorageBufferArrayNonUniformIndexing != 0 ? 1u : 0u,
                                RuntimeDescriptorArray = 1u,
                                DescriptorBindingPartiallyBound = partiallyBound ? 1u : 0u,
                                DescriptorBindingSampledImageUpdateAfterBind = updateAfterBind ? 1u : 0u,
                                DescriptorBindingStorageBufferUpdateAfterBind = storageBufferUpdateAfterBind ? 1u : 0u,
                                DescriptorBindingVariableDescriptorCount = variableCount ? 1u : 0u,
                                DescriptorBindingUpdateUnusedWhilePending = updateUnused ? 1u : 0u
                            };
                            ChainFeature(&indexingExt, &indexingExt.PNext, ref deviceCreatePNext);
                        }
                    }

                    if (deviceExtensions.Contains(VK_KHR_TIMELINE_SEMAPHORE_EXTENSION_NAME))
                    {
                        var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &timelineExt };
                        inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                        if (timelineExt.TimelineSemaphore != 0)
                        {
                            supportsTimelineSemaphore = true;
                            AddDevExtIfPresent(VK_KHR_TIMELINE_SEMAPHORE_EXTENSION_NAME);
                            timelineExt = new VkPhysicalDeviceTimelineSemaphoreFeatures
                            {
                                SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES,
                                TimelineSemaphore = 1u
                            };
                            ChainFeature(&timelineExt, &timelineExt.PNext, ref deviceCreatePNext);
                        }
                    }

                    if (deviceExtensions.Contains(VK_KHR_BUFFER_DEVICE_ADDRESS_EXTENSION_NAME))
                    {
                        var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &bdaExt };
                        inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                        if (bdaExt.BufferDeviceAddress != 0)
                        {
                            supportsBufferDeviceAddress = true;
                            AddDevExtIfPresent(VK_KHR_BUFFER_DEVICE_ADDRESS_EXTENSION_NAME);
                            bdaExt = new VkPhysicalDeviceBufferDeviceAddressFeatures
                            {
                                SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_BUFFER_DEVICE_ADDRESS_FEATURES,
                                BufferDeviceAddress = 1u
                            };
                            ChainFeature(&bdaExt, &bdaExt.PNext, ref deviceCreatePNext);
                        }
                    }

                    if (deviceExtensions.Contains(VK_EXT_SCALAR_BLOCK_LAYOUT_EXTENSION_NAME))
                    {
                        var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &scalarExt };
                        inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                        if (scalarExt.ScalarBlockLayout != 0)
                        {
                            supportsScalarBlockLayout = true;
                            AddDevExtIfPresent(VK_EXT_SCALAR_BLOCK_LAYOUT_EXTENSION_NAME);
                            scalarExt = new VkPhysicalDeviceScalarBlockLayoutFeatures
                            {
                                SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SCALAR_BLOCK_LAYOUT_FEATURES,
                                ScalarBlockLayout = 1u
                            };
                            ChainFeature(&scalarExt, &scalarExt.PNext, ref deviceCreatePNext);
                        }
                    }

                    if (deviceExtensions.Contains(VK_EXT_HOST_QUERY_RESET_EXTENSION_NAME))
                    {
                        var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &hostQueryResetExt };
                        inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                        if (hostQueryResetExt.HostQueryReset != 0)
                        {
                            supportsHostQueryReset = true;
                            AddDevExtIfPresent(VK_EXT_HOST_QUERY_RESET_EXTENSION_NAME);
                            hostQueryResetExt = new VkPhysicalDeviceHostQueryResetFeatures
                            {
                                SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_HOST_QUERY_RESET_FEATURES,
                                HostQueryReset = 1u
                            };
                            ChainFeature(&hostQueryResetExt, &hostQueryResetExt.PNext, ref deviceCreatePNext);
                        }
                    }
                }
            }

            if (!supportsVulkan13 && inst.GetPhysicalDeviceFeatures2 != null)
            {
                bool canEnableDynamicRenderingExt = deviceExtensions.Contains(VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME)
                    && (supportsVulkan12
                        || (deviceExtensions.Contains(VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME)
                            && deviceExtensions.Contains(VK_KHR_DEPTH_STENCIL_RESOLVE_EXTENSION_NAME)));
                if (canEnableDynamicRenderingExt)
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &dynamicRenderingExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (dynamicRenderingExt.DynamicRendering != 0)
                    {
                        supportsDynamicRendering = true;
                        if (!supportsVulkan12)
                        {
                            AddDevExtIfPresent(VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME);
                            AddDevExtIfPresent(VK_KHR_DEPTH_STENCIL_RESOLVE_EXTENSION_NAME);
                        }
                        AddDevExtIfPresent(VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME);
                        dynamicRenderingExt = new VkPhysicalDeviceDynamicRenderingFeatures
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES,
                            DynamicRendering = 1u
                        };
                        ChainFeature(&dynamicRenderingExt, &dynamicRenderingExt.PNext, ref deviceCreatePNext);
                    }
                }

                if (deviceExtensions.Contains(VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &sync2Ext };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (sync2Ext.Synchronization2 != 0)
                    {
                        supportsSynchronization2 = true;
                        AddDevExtIfPresent(VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME);
                        sync2Ext = new VkPhysicalDeviceSynchronization2Features
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES,
                            Synchronization2 = 1u
                        };
                        ChainFeature(&sync2Ext, &sync2Ext.PNext, ref deviceCreatePNext);
                    }
                }

                if (deviceExtensions.Contains(VK_EXT_SHADER_DEMOTE_TO_HELPER_INVOCATION_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &demoteExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (demoteExt.ShaderDemoteToHelperInvocation != 0)
                    {
                        supportsDemoteToHelperInvocation = true;
                        AddDevExtIfPresent(VK_EXT_SHADER_DEMOTE_TO_HELPER_INVOCATION_EXTENSION_NAME);
                        demoteExt = new VkPhysicalDeviceShaderDemoteToHelperInvocationFeatures
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_DEMOTE_TO_HELPER_INVOCATION_FEATURES,
                            ShaderDemoteToHelperInvocation = 1u
                        };
                        ChainFeature(&demoteExt, &demoteExt.PNext, ref deviceCreatePNext);
                    }
                }

                if (deviceExtensions.Contains(VK_EXT_PIPELINE_CREATION_CACHE_CONTROL_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &pcccExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (pcccExt.PipelineCreationCacheControl != 0)
                    {
                        supportsPipelineCreationCacheControl = true;
                        AddDevExtIfPresent(VK_EXT_PIPELINE_CREATION_CACHE_CONTROL_EXTENSION_NAME);
                        pcccExt = new VkPhysicalDevicePipelineCreationCacheControlFeatures
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PIPELINE_CREATION_CACHE_CONTROL_FEATURES,
                            PipelineCreationCacheControl = 1u
                        };
                        ChainFeature(&pcccExt, &pcccExt.PNext, ref deviceCreatePNext);
                    }
                }

                if (deviceExtensions.Contains(VK_EXT_EXTENDED_DYNAMIC_STATE_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &eds1Ext };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (eds1Ext.ExtendedDynamicState != 0)
                    {
                        supportsEds1 = true;
                        AddDevExtIfPresent(VK_EXT_EXTENDED_DYNAMIC_STATE_EXTENSION_NAME);
                        eds1Ext = new VkPhysicalDeviceExtendedDynamicStateFeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_FEATURES_EXT,
                            ExtendedDynamicState = 1u
                        };
                        ChainFeature(&eds1Ext, &eds1Ext.PNext, ref deviceCreatePNext);
                    }
                }

                if (deviceExtensions.Contains(VK_EXT_EXTENDED_DYNAMIC_STATE_2_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &eds2Ext };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (eds2Ext.ExtendedDynamicState2 != 0)
                    {
                        supportsEds2 = true;
                        AddDevExtIfPresent(VK_EXT_EXTENDED_DYNAMIC_STATE_2_EXTENSION_NAME);
                        eds2Ext = new VkPhysicalDeviceExtendedDynamicState2FeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_2_FEATURES_EXT,
                            ExtendedDynamicState2 = 1u
                        };
                        ChainFeature(&eds2Ext, &eds2Ext.PNext, ref deviceCreatePNext);
                    }
                }
            }

            if (!supportsVulkan14 && hasPushDescriptorExt && pushDescProps.MaxPushDescriptors > 0)
            {
                AddDevExtIfPresent(VK_KHR_PUSH_DESCRIPTOR_EXTENSION_NAME);
                supportsPushDescriptor = true;
                maxPushDescriptors = pushDescProps.MaxPushDescriptors;
            }

            if (inst.GetPhysicalDeviceFeatures2 != null)
            {
                if (deviceExtensions.Contains(VK_EXT_EXTENDED_DYNAMIC_STATE_3_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &eds3Ext };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    supportsEds3PolygonMode = eds3Ext.ExtendedDynamicState3PolygonMode != 0;
                    supportsEds3DepthClamp = eds3Ext.ExtendedDynamicState3DepthClampEnable != 0;
                    supportsEds3ColorBlendEnable = eds3Ext.ExtendedDynamicState3ColorBlendEnable != 0;
                    supportsEds3ColorBlendEquation = eds3Ext.ExtendedDynamicState3ColorBlendEquation != 0;
                    supportsEds3ColorWriteMask = eds3Ext.ExtendedDynamicState3ColorWriteMask != 0;
                    supportsEds3AlphaToCoverage = eds3Ext.ExtendedDynamicState3AlphaToCoverageEnable != 0;
                    supportsEds3 = supportsEds3PolygonMode || supportsEds3DepthClamp || supportsEds3ColorBlendEnable
                        || supportsEds3ColorBlendEquation || supportsEds3ColorWriteMask || supportsEds3AlphaToCoverage;
                    if (supportsEds3)
                    {
                        AddDevExtIfPresent(VK_EXT_EXTENDED_DYNAMIC_STATE_3_EXTENSION_NAME);
                        eds3Ext = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_3_FEATURES_EXT,
                            ExtendedDynamicState3PolygonMode = supportsEds3PolygonMode ? 1u : 0u,
                            ExtendedDynamicState3DepthClampEnable = supportsEds3DepthClamp ? 1u : 0u,
                            ExtendedDynamicState3ColorBlendEnable = supportsEds3ColorBlendEnable ? 1u : 0u,
                            ExtendedDynamicState3ColorBlendEquation = supportsEds3ColorBlendEquation ? 1u : 0u,
                            ExtendedDynamicState3ColorWriteMask = supportsEds3ColorWriteMask ? 1u : 0u,
                            ExtendedDynamicState3AlphaToCoverageEnable = supportsEds3AlphaToCoverage ? 1u : 0u
                        };
                        ChainFeature(&eds3Ext, &eds3Ext.PNext, ref deviceCreatePNext);
                    }
                }

                if (supportsDynamicRendering && deviceExtensions.Contains(VK_EXT_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &unusedAttachExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (unusedAttachExt.DynamicRenderingUnusedAttachments != 0)
                    {
                        supportsDynamicRenderingUnusedAttachments = true;
                        AddDevExtIfPresent(VK_EXT_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_EXTENSION_NAME);
                        unusedAttachExt = new VkPhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_FEATURES_EXT,
                            DynamicRenderingUnusedAttachments = 1u
                        };
                        ChainFeature(&unusedAttachExt, &unusedAttachExt.PNext, ref deviceCreatePNext);
                    }
                }

                string? robustnessExtName = deviceExtensions.Contains(VK_KHR_ROBUSTNESS_2_EXTENSION_NAME)
                    ? VK_KHR_ROBUSTNESS_2_EXTENSION_NAME
                    : deviceExtensions.Contains(VK_EXT_ROBUSTNESS_2_EXTENSION_NAME)
                        ? VK_EXT_ROBUSTNESS_2_EXTENSION_NAME
                        : null;
                if (robustnessExtName != null)
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &robustness2Ext };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (robustness2Ext.NullDescriptor != 0)
                    {
                        supportsRobustness2NullDescriptor = true;
                        AddDevExtIfPresent(robustnessExtName);
                        robustness2Ext = new VkPhysicalDeviceRobustness2FeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ROBUSTNESS_2_FEATURES_EXT,
                            NullDescriptor = 1u
                        };
                        ChainFeature(&robustness2Ext, &robustness2Ext.PNext, ref deviceCreatePNext);
                    }
                }

                if (deviceExtensions.Contains(VK_EXT_CUSTOM_BORDER_COLOR_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &customBorderExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (customBorderExt.CustomBorderColors != 0)
                    {
                        supportsCustomBorderColor = true;
                        bool withoutFormat = customBorderExt.CustomBorderColorWithoutFormat != 0;
                        AddDevExtIfPresent(VK_EXT_CUSTOM_BORDER_COLOR_EXTENSION_NAME);
                        customBorderExt = new VkPhysicalDeviceCustomBorderColorFeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_CUSTOM_BORDER_COLOR_FEATURES_EXT,
                            CustomBorderColors = 1u,
                            CustomBorderColorWithoutFormat = withoutFormat ? 1u : 0u
                        };
                        ChainFeature(&customBorderExt, &customBorderExt.PNext, ref deviceCreatePNext);
                    }
                }

                if (deviceExtensions.Contains(VK_EXT_MEMORY_PRIORITY_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &memPriorityExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (memPriorityExt.MemoryPriority != 0)
                    {
                        supportsMemoryPriority = true;
                        AddDevExtIfPresent(VK_EXT_MEMORY_PRIORITY_EXTENSION_NAME);
                        memPriorityExt = new VkPhysicalDeviceMemoryPriorityFeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PRIORITY_FEATURES_EXT,
                            MemoryPriority = 1u
                        };
                        ChainFeature(&memPriorityExt, &memPriorityExt.PNext, ref deviceCreatePNext);
                    }
                }

                if (supportsMemoryPriority && deviceExtensions.Contains(VK_EXT_PAGEABLE_DEVICE_LOCAL_MEMORY_EXTENSION_NAME))
                {
                    var q = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &pageableMemExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &q);
                    if (pageableMemExt.PageableDeviceLocalMemory != 0)
                    {
                        supportsPageableDeviceLocalMemory = true;
                        AddDevExtIfPresent(VK_EXT_PAGEABLE_DEVICE_LOCAL_MEMORY_EXTENSION_NAME);
                        pageableMemExt = new VkPhysicalDevicePageableDeviceLocalMemoryFeaturesEXT
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PAGEABLE_DEVICE_LOCAL_MEMORY_FEATURES_EXT,
                            PageableDeviceLocalMemory = 1u
                        };
                        ChainFeature(&pageableMemExt, &pageableMemExt.PNext, ref deviceCreatePNext);
                    }
                }
            }

            if (hasPortabilitySubset && inst.GetPhysicalDeviceFeatures2 != null)
            {
                var pFeats2 = new VkPhysicalDeviceFeatures2
                {
                    SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,
                    PNext = &portabilityFeatures
                };
                inst.GetPhysicalDeviceFeatures2(physicalDevice, &pFeats2);
                supportsImageViewFormatSwizzle = portabilityFeatures.ImageViewFormatSwizzle != 0;
                supportsMutableComparisonSamplers = portabilityFeatures.MutableComparisonSamplers != 0;
                supportsPointPolygons = portabilityFeatures.PointPolygons != 0;
                supportsImageViewFormatReinterpretation = portabilityFeatures.ImageViewFormatReinterpretation != 0;
                ChainFeature(&portabilityFeatures, &portabilityFeatures.PNext, ref deviceCreatePNext);
            }

            if (!options.DisableZeroCopyPresentation)
            {
                AddDevExtIfPresent(VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME);
                AddDevExtIfPresent(VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME);
                AddDevExtIfPresent(VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME);
                AddDevExtIfPresent(VK_KHR_EXTERNAL_SEMAPHORE_EXTENSION_NAME);

                if (OperatingSystem.IsWindows())
                {
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_MEMORY_WIN32_EXTENSION_NAME);
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_SEMAPHORE_WIN32_EXTENSION_NAME);
                }
                else if (OperatingSystem.IsLinux())
                {
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME);
                    AddDevExtIfPresent(VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME);
                    AddDevExtIfPresent(VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME);
                }
            }

            byte** ppDevExts = null;
            if (enabledDeviceExts.Count > 0)
            {
                nint devExtArrayMem = Marshal.AllocHGlobal(checked(enabledDeviceExts.Count * sizeof(nint)));
                stringAllocs.Add(devExtArrayMem);
                ppDevExts = (byte**)devExtArrayMem;
                for (int i = 0; i < enabledDeviceExts.Count; i++)
                {
                    ppDevExts[i] = AllocAsciiString(enabledDeviceExts[i], stringAllocs);
                }
            }

            var deviceInfo = new VkDeviceCreateInfo
            {
                PNext = deviceCreatePNext,
                SType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO,
                QueueCreateInfoCount = queueInfoCount,
                PQueueCreateInfos = queueInfos,
                EnabledExtensionCount = (uint)enabledDeviceExts.Count,
                PpEnabledExtensionNames = ppDevExts,
                PEnabledFeatures = &enabledFeatures
            };

            CheckResult(inst.CreateDevice(physicalDevice, &deviceInfo, null, &device), "vkCreateDevice");
            dev = new DeviceDispatch(inst.GetDeviceProcAddr, device);

            // Fail-closed capability gating against actually resolved device entry points.
            supportsDynamicRendering = supportsDynamicRendering && dev.CmdBeginRendering != null && dev.CmdEndRendering != null;
            supportsDynamicRenderingUnusedAttachments = supportsDynamicRendering && supportsDynamicRenderingUnusedAttachments;
            supportsSynchronization2 = supportsSynchronization2 && dev.CmdPipelineBarrier2 != null && dev.QueueSubmit2 != null && dev.CmdWriteTimestamp2 != null;
            supportsTimelineSemaphore = supportsTimelineSemaphore && dev.WaitSemaphores != null && dev.SignalSemaphore != null && dev.GetSemaphoreCounterValue != null;
            supportsBufferDeviceAddress = supportsBufferDeviceAddress && dev.GetBufferDeviceAddress != null;
            supportsHostQueryReset = supportsHostQueryReset && dev.ResetQueryPool != null;
            supportsPushDescriptor = supportsPushDescriptor && dev.CmdPushDescriptorSet != null && maxPushDescriptors > 0;
            if (!supportsPushDescriptor) maxPushDescriptors = 0u;
            supportsEds1 = supportsEds1 && dev.CmdSetCullMode != null && dev.CmdSetFrontFace != null && dev.CmdSetPrimitiveTopology != null
                && dev.CmdSetDepthTestEnable != null && dev.CmdSetDepthWriteEnable != null && dev.CmdSetDepthCompareOp != null
                && dev.CmdSetStencilTestEnable != null && dev.CmdSetStencilOp != null;
            supportsEds2 = supportsEds2
                && dev.CmdSetDepthBiasEnable != null
                && dev.CmdSetPrimitiveRestartEnable != null
                && dev.CmdSetRasterizerDiscardEnable != null;
            supportsEds3PolygonMode = supportsEds3PolygonMode && dev.CmdSetPolygonModeEXT != null;
            supportsEds3DepthClamp = supportsEds3DepthClamp && dev.CmdSetDepthClampEnableEXT != null;
            supportsEds3ColorBlendEnable = supportsEds3ColorBlendEnable && dev.CmdSetColorBlendEnableEXT != null;
            supportsEds3ColorBlendEquation = supportsEds3ColorBlendEquation && dev.CmdSetColorBlendEquationEXT != null;
            supportsEds3ColorWriteMask = supportsEds3ColorWriteMask && dev.CmdSetColorWriteMaskEXT != null;
            supportsEds3AlphaToCoverage = supportsEds3AlphaToCoverage && dev.CmdSetAlphaToCoverageEnableEXT != null;
            supportsEds3 = supportsEds3PolygonMode || supportsEds3DepthClamp || supportsEds3ColorBlendEnable
                || supportsEds3ColorBlendEquation || supportsEds3ColorWriteMask || supportsEds3AlphaToCoverage;
            supportsPageableDeviceLocalMemory = supportsPageableDeviceLocalMemory && supportsMemoryPriority && dev.SetDeviceMemoryPriorityEXT != null;

            nint queue = 0;
            dev.GetDeviceQueue(device, queueFamilyIndex, 0, &queue);

            nint asyncComputeQueue = 0;
            uint asyncComputeQueueFamilyIndex = queueFamilyIndex;
            if (queueSel.HasDedicatedComputeFamily)
            {
                dev.GetDeviceQueue(device, queueSel.ComputeQueueFamilyIndex, 0, &asyncComputeQueue);
                asyncComputeQueueFamilyIndex = queueSel.ComputeQueueFamilyIndex;
            }
            else if (asyncCompute && queueSel.HasSecondaryGraphicsQueue)
            {
                dev.GetDeviceQueue(device, queueFamilyIndex, 1, &asyncComputeQueue);
                asyncComputeQueueFamilyIndex = queueFamilyIndex;
            }

            nint transferQueue = 0;
            uint transferQueueFamilyIndex = queueFamilyIndex;
            if (queueSel.HasDedicatedTransferFamily)
            {
                dev.GetDeviceQueue(device, queueSel.TransferQueueFamilyIndex, 0, &transferQueue);
                transferQueueFamilyIndex = queueSel.TransferQueueFamilyIndex;
            }

            var cmdPoolInfo = new VkCommandPoolCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                Flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT,
                QueueFamilyIndex = queueFamilyIndex
            };
            CheckResult(dev.CreateCommandPool(device, &cmdPoolInfo, null, &commandPool), "vkCreateCommandPool");

            var cmdAllocInfo = new VkCommandBufferAllocateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                CommandPool = commandPool,
                Level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                CommandBufferCount = (uint)slotCount
            };
            var commandBuffers = new nint[slotCount];
            fixed (nint* pCmds = commandBuffers)
            {
                CheckResult(dev.AllocateCommandBuffers(device, &cmdAllocInfo, pCmds), "vkAllocateCommandBuffers");
            }

            for (int i = 0; i < slotCount; i++)
            {
                var slotPoolInfo = new VkCommandPoolCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                    Flags = VK_COMMAND_POOL_CREATE_TRANSIENT_BIT,
                    QueueFamilyIndex = queueFamilyIndex
                };
                ulong sp = 0;
                CheckResult(dev.CreateCommandPool(device, &slotPoolInfo, null, &sp), "vkCreateCommandPool(slot)");
                slotCommandPools[i] = sp;

                var slotCmdAlloc = new VkCommandBufferAllocateInfo
                {
                    SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                    CommandPool = sp,
                    Level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                    CommandBufferCount = 1
                };
                nint scmd = 0;
                CheckResult(dev.AllocateCommandBuffers(device, &slotCmdAlloc, &scmd), "vkAllocateCommandBuffers(slot)");
                slotCommandBuffers[i] = scmd;

                var xferPoolInfo = new VkCommandPoolCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                    Flags = VK_COMMAND_POOL_CREATE_TRANSIENT_BIT,
                    QueueFamilyIndex = transferQueueFamilyIndex
                };
                ulong xp = 0;
                CheckResult(dev.CreateCommandPool(device, &xferPoolInfo, null, &xp), "vkCreateCommandPool(transfer)");
                transferCommandPools[i] = xp;

                var xferCmdAlloc = new VkCommandBufferAllocateInfo
                {
                    SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO,
                    CommandPool = xp,
                    Level = VK_COMMAND_BUFFER_LEVEL_PRIMARY,
                    CommandBufferCount = 1
                };
                nint xcmd = 0;
                CheckResult(dev.AllocateCommandBuffers(device, &xferCmdAlloc, &xcmd), "vkAllocateCommandBuffers(transfer)");
                transferCommandBuffers[i] = xcmd;
            }

            if (supportsComputeQueue || queueSel.HasDedicatedComputeFamily)
            {
                var asyncPoolInfo = new VkCommandPoolCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO,
                    Flags = VK_COMMAND_POOL_CREATE_TRANSIENT_BIT,
                    QueueFamilyIndex = asyncComputeQueueFamilyIndex
                };
                CheckResult(dev.CreateCommandPool(device, &asyncPoolInfo, null, &asyncComputeCommandPool), "vkCreateCommandPool(asyncCompute)");
            }

            var fenceInfo = new VkFenceCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO
            };
            for (int i = 0; i < slotCount; i++)
            {
                ulong f = 0;
                CheckResult(dev.CreateFence(device, &fenceInfo, null, &f), "vkCreateFence");
                submitFences[i] = f;
            }

            var pipelineCacheUuid = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                pipelineCacheUuid[i] = selectedProps.PipelineCacheUUID[i];
            }

            VkPhysicalDeviceMemoryProperties memProps = default;
            inst.GetPhysicalDeviceMemoryProperties(physicalDevice, &memProps);

            var enabledExtSet = new HashSet<string>(enabledDeviceExts, StringComparer.Ordinal);
            var zeroCopyCaps = VulkanZeroCopyInterop.ProbeCapabilities(
                inst,
                physicalDevice,
                dev,
                enabledExtSet,
                options.DisableZeroCopyPresentation);

            var modernCaps = new VulkanModernDeviceCapabilities(
                EffectiveApiVersion: effectiveApiVersion,
                MaxSpirVVersion: VulkanPhysicalDeviceProbe.ResolveMaxSpirVVersion(effectiveApiVersion),
                SupportsDynamicRendering: supportsDynamicRendering,
                SupportsDynamicRenderingUnusedAttachments: supportsDynamicRenderingUnusedAttachments,
                SupportsSynchronization2: supportsSynchronization2,
                SupportsTimelineSemaphore: supportsTimelineSemaphore,
                SupportsBufferDeviceAddress: supportsBufferDeviceAddress,
                SupportsScalarBlockLayout: supportsScalarBlockLayout,
                SupportsDemoteToHelperInvocation: supportsDemoteToHelperInvocation,
                SupportsHostQueryReset: supportsHostQueryReset,
                SupportsPipelineCreationCacheControl: supportsPipelineCreationCacheControl,
                SupportsPushDescriptor: supportsPushDescriptor,
                MaxPushDescriptors: maxPushDescriptors,
                SupportsExtendedDynamicState: supportsEds1,
                SupportsExtendedDynamicState2: supportsEds2,
                SupportsExtendedDynamicState3: supportsEds3,
                SupportsExtendedDynamicState3PolygonMode: supportsEds3PolygonMode,
                SupportsExtendedDynamicState3DepthClampEnable: supportsEds3DepthClamp,
                SupportsExtendedDynamicState3ColorBlendEnable: supportsEds3ColorBlendEnable,
                SupportsExtendedDynamicState3ColorBlendEquation: supportsEds3ColorBlendEquation,
                SupportsExtendedDynamicState3ColorWriteMask: supportsEds3ColorWriteMask,
                SupportsExtendedDynamicState3AlphaToCoverageEnable: supportsEds3AlphaToCoverage,
                SupportsRobustness2NullDescriptor: supportsRobustness2NullDescriptor,
                SupportsCustomBorderColor: supportsCustomBorderColor,
                SupportsMemoryPriority: supportsMemoryPriority,
                SupportsPageableDeviceLocalMemory: supportsPageableDeviceLocalMemory,
                SupportsStorageBufferUpdateAfterBind: storageBufferUpdateAfterBind,
                HasDedicatedComputeFamily: queueSel.HasDedicatedComputeFamily,
                ComputeQueueFamilyIndex: asyncComputeQueueFamilyIndex,
                HasDedicatedTransferFamily: queueSel.HasDedicatedTransferFamily,
                TransferQueueFamilyIndex: transferQueueFamilyIndex);

            var caps = VulkanPhysicalDeviceProbe.BuildCapabilities(inst, physicalDevice, selectedProps, enabledFeatures, supportsComputeQueue,
                supportsMirrorClamp, bindless, counted && dev.CmdDrawIndexedIndirectCount != null, asyncCompute,
                partiallyBound, updateAfterBind, variableCount, indexingProps, hasIndexingProps, shaderOutputLayer,
                zeroCopyCaps, supportsMemoryBudget, memProps, shaderOutputViewportIndex,
                supportsNegativeViewportHeight,
                hasPortabilitySubset,
                supportsImageViewFormatSwizzle,
                supportsMutableComparisonSamplers,
                supportsPointPolygons,
                supportsImageViewFormatReinterpretation,
                minVertexInputBindingStrideAlignment,
                in modernCaps);

            IShaderArtifactShareHub artifactHub = options.ArtifactShareHub ?? ShaderArtifactShareHub.Default;
            if (!string.IsNullOrWhiteSpace(options.PipelineCacheDirectory))
            {
                StringComparison pathComparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                string requestedRoot = Path.GetFullPath(options.PipelineCacheDirectory);
                string hubRoot = Path.GetFullPath(artifactHub.DiskCacheDirectory);
                if (string.Equals(requestedRoot, hubRoot, pathComparison))
                {
                    pipelineDiskHub = artifactHub;
                }
                else
                {
                    pipelineDiskCache = new PersistentShaderDiskCache(
                        new ShaderDiskCacheOptions(
                            CacheDirectory: requestedRoot,
                            CodeFingerprintOverride: artifactHub.CodeFingerprint));
                    ownsPipelineDiskCache = true;
                }
            }
            else
            {
                pipelineDiskHub = artifactHub;
            }

            var targetProfile = VulkanShaderTargetProfile.FromCapabilities(caps, enabledFeatures.ImageCubeArray != 0);
            string pipelineCacheBlobName = VulkanContext.ComputePipelineCacheBlobName(
                selectedProps.VendorID,
                selectedProps.DeviceID,
                pipelineCacheUuid);
            ShaderContentDigest pipelineCacheStampDigest = VulkanContext.ComputePipelineCacheStampDigest(
                selectedProps.VendorID,
                selectedProps.DeviceID,
                selectedProps.DriverVersion,
                pipelineCacheUuid,
                caps.DeviceName,
                effectiveApiVersion,
                caps,
                targetProfile,
                enabledDeviceExts,
                in enabledFeatures,
                artifactHub.CodeFingerprint);

            byte[]? initialCacheData = pipelineDiskCache != null
                ? VulkanContext.TryLoadNamespacedPipelineCacheData(
                    pipelineDiskCache,
                    pipelineCacheBlobName,
                    pipelineCacheStampDigest,
                    selectedProps.VendorID,
                    selectedProps.DeviceID,
                    pipelineCacheUuid)
                : VulkanContext.TryLoadNamespacedPipelineCacheData(
                    pipelineDiskHub!,
                    pipelineCacheBlobName,
                    pipelineCacheStampDigest,
                    selectedProps.VendorID,
                    selectedProps.DeviceID,
                    pipelineCacheUuid);

            nuint loadedPipelineCacheSize = 0;
            if (initialCacheData != null && initialCacheData.Length > 0)
            {
                fixed (byte* pCacheData = initialCacheData)
                {
                    var cacheInfo = new VkPipelineCacheCreateInfo
                    {
                        SType = VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO,
                        InitialDataSize = (nuint)initialCacheData.Length,
                        PInitialData = pCacheData
                    };
                    if (dev.CreatePipelineCache(device, &cacheInfo, null, &pipelineCache) != VK_SUCCESS || pipelineCache == 0)
                    {
                        if (pipelineCache != 0)
                        {
                            dev.DestroyPipelineCache(device, pipelineCache, null);
                            pipelineCache = 0;
                        }
                        var emptyInfo = new VkPipelineCacheCreateInfo
                        {
                            SType = VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO
                        };
                        CheckResult(dev.CreatePipelineCache(device, &emptyInfo, null, &pipelineCache), "vkCreatePipelineCache(Fallback)");
                    }
                    else
                    {
                        loadedPipelineCacheSize = (nuint)initialCacheData.Length;
                    }
                }
            }
            else
            {
                var cacheInfo = new VkPipelineCacheCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO
                };
                CheckResult(dev.CreatePipelineCache(device, &cacheInfo, null, &pipelineCache), "vkCreatePipelineCache");
            }

            var ctx = new VulkanContext(
                instance,
                inst,
                physicalDevice,
                device,
                dev,
                queue,
                queueFamilyIndex,
                commandPool,
                commandBuffers,
                submitFences,
                pipelineCache,
                loadedPipelineCacheSize,
                selectedProps.VendorID,
                selectedProps.DeviceID,
                pipelineCacheUuid,
                memProps,
                caps,
                zeroCopyCaps,
                selectedProps.Limits,
                pipelineDiskCache,
                ownsPipelineDiskCache,
                pipelineCacheBlobName,
                pipelineCacheStampDigest,
                pipelineDiskHub,
                asyncComputeQueue,
                asyncComputeQueueFamilyIndex,
                transferQueue,
                transferQueueFamilyIndex,
                slotCommandPools,
                slotCommandBuffers,
                transferCommandPools,
                transferCommandBuffers,
                asyncComputeCommandPool)
            {
                TimestampValidBits = families[queueFamilyIndex].TimestampValidBits
            };

            return ctx;
        }
        catch
        {
            if (ownsPipelineDiskCache)
            {
                pipelineDiskCache?.Dispose();
            }
            if (dev != null && device != 0)
            {
                _ = dev.DeviceWaitIdle(device);
                if (pipelineCache != 0) dev.DestroyPipelineCache(device, pipelineCache, null);
                for (int i = 0; i < submitFences.Length; i++)
                {
                    if (submitFences[i] != 0) dev.DestroyFence(device, submitFences[i], null);
                }
                for (int i = 0; i < slotCommandPools.Length; i++)
                {
                    if (slotCommandPools[i] != 0) dev.DestroyCommandPool(device, slotCommandPools[i], null);
                }
                for (int i = 0; i < transferCommandPools.Length; i++)
                {
                    if (transferCommandPools[i] != 0) dev.DestroyCommandPool(device, transferCommandPools[i], null);
                }
                if (asyncComputeCommandPool != 0) dev.DestroyCommandPool(device, asyncComputeCommandPool, null);
                if (commandPool != 0) dev.DestroyCommandPool(device, commandPool, null);
                dev.DestroyDevice(device, null);
            }
            if (inst != null && instance != 0)
            {
                inst.DestroyInstance(instance, null);
            }
            throw;
        }
        finally
        {
            foreach (nint mem in stringAllocs)
            {
                Marshal.FreeHGlobal(mem);
            }
        }
    }

    private static bool IsEnvEnabled(string envVar)
    {
        string? raw = Environment.GetEnvironmentVariable(envVar)?.Trim();
        return raw is "1" or "true" or "TRUE" or "True" or "yes" or "YES" or "on" or "ON";
    }
}
