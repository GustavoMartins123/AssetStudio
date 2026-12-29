using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    IShaderArtifactShareHub? ArtifactShareHub = null);

/// <summary>Selects the adapter, enables supported extensions and transfers the native handles to the context.</summary>
internal static unsafe class VulkanDeviceFactory
{
    internal static VulkanContext Create(VulkanContextOptions options)
    {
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

        uint targetApiVersion = instanceVersion >= VK_API_VERSION_1_2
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
        var submitFences = new ulong[VulkanContext.CommandRingSlots];
        ulong pipelineCache = 0;
        PersistentShaderDiskCache? pipelineDiskCache = null;
        IShaderArtifactShareHub? pipelineDiskHub = null;
        bool ownsPipelineDiskCache = false;
        var stringAllocs = new List<nint>(16);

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

            // Enumerate and select physical device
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

            // Enable supported optional device features safely (honoring real physical-device capabilities and test gating options)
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
                ShaderCullDistance = supportedFeatures.ShaderCullDistance
            };

            var enabledDeviceExts = new List<string>(6);
            bool hasPortabilitySubset = deviceExtensions.Contains(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME);
            if (hasPortabilitySubset)
            {
                enabledDeviceExts.Add(VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME);
            }
            bool hasMaintenance1 = deviceExtensions.Contains(VK_KHR_MAINTENANCE_1_EXTENSION_NAME);
            if (selectedProps.ApiVersion < VK_API_VERSION_1_1 && hasMaintenance1)
            {
                enabledDeviceExts.Add(VK_KHR_MAINTENANCE_1_EXTENSION_NAME);
            }
            bool supportsNegativeViewportHeight = selectedProps.ApiVersion >= VK_API_VERSION_1_1 || hasMaintenance1;
            bool supportsMemoryBudget = false;
            if (deviceExtensions.Contains(VK_EXT_MEMORY_BUDGET_EXTENSION_NAME) && inst.GetPhysicalDeviceMemoryProperties2 != null)
            {
                enabledDeviceExts.Add(VK_EXT_MEMORY_BUDGET_EXTENSION_NAME);
                supportsMemoryBudget = true;
            }
            bool supportsMirrorClamp = false;
            bool supportsVulkan12 = targetApiVersion >= VK_API_VERSION_1_2 && selectedProps.ApiVersion >= VK_API_VERSION_1_2;

            uint familyCount = 0;
            inst.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, null);
            var families = new VkQueueFamilyProperties[familyCount];
            fixed (VkQueueFamilyProperties* props = families)
                inst.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &familyCount, props);
            bool asyncCompute = !options.DisableAsyncCompute && supportsComputeQueue && families[queueFamilyIndex].QueueCount >= 2;
            float* priorities = stackalloc float[2] { 1f, 1f };
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO,
                QueueFamilyIndex = queueFamilyIndex,
                QueueCount = asyncCompute ? 2u : 1u,
                PQueuePriorities = priorities
            };

            var indexing12 = new VkPhysicalDeviceVulkan12Features { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES };
            var indexingExt = new VkPhysicalDeviceDescriptorIndexingFeatures { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_FEATURES };
            var indexingProps = new VkPhysicalDeviceDescriptorIndexingProperties { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_PROPERTIES };
            var portabilityFeatures = new VkPhysicalDevicePortabilitySubsetFeaturesKHR { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PORTABILITY_SUBSET_FEATURES_KHR };
            var portabilityProps = new VkPhysicalDevicePortabilitySubsetPropertiesKHR { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PORTABILITY_SUBSET_PROPERTIES_KHR };
            bool hasIndexingProps = false;
            bool supportsImageViewFormatSwizzle = !hasPortabilitySubset;
            bool supportsMutableComparisonSamplers = !hasPortabilitySubset;
            bool supportsPointPolygons = !hasPortabilitySubset;
            bool supportsImageViewFormatReinterpretation = !hasPortabilitySubset;
            uint minVertexInputBindingStrideAlignment = 1u;
            bool bindless = false;
            bool partiallyBound = false;
            bool updateAfterBind = false;
            bool variableCount = false;
            bool counted = false;
            bool shaderOutputLayer = false;
            bool shaderOutputViewportIndex = false;
            void* deviceCreatePNext = null;

            bool hasDescriptorIndexingExt = deviceExtensions.Contains(VK_EXT_DESCRIPTOR_INDEXING_EXTENSION_NAME);
            bool hasDrawIndirectCountExt = deviceExtensions.Contains(VK_KHR_DRAW_INDIRECT_COUNT_EXTENSION_NAME);
            bool hasViewportIndexLayerExt = deviceExtensions.Contains(VK_EXT_SHADER_VIEWPORT_INDEX_LAYER_EXTENSION_NAME);

            if ((supportsVulkan12 || hasDescriptorIndexingExt) && inst.GetPhysicalDeviceProperties2 != null)
            {
                var props2 = new VkPhysicalDeviceProperties2
                {
                    SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                    PNext = &indexingProps
                };
                inst.GetPhysicalDeviceProperties2(physicalDevice, &props2);
                hasIndexingProps = true;
            }

            if (supportsVulkan12)
            {
                if (inst.GetPhysicalDeviceFeatures2 == null)
                    throw new InvalidOperationException("Vulkan 1.2 did not expose vkGetPhysicalDeviceFeatures2.");
                var query = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &indexing12 };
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
                variableCount = bindless && indexing12.VariableCount != 0;
                bool updateUnused = bindless && indexing12.UpdateUnused != 0;
                bool mirrorClamp12 = indexing12.SamplerMirrorClampToEdge != 0;
                shaderOutputLayer = indexing12.ShaderOutputLayer != 0;
                shaderOutputViewportIndex = indexing12.ShaderOutputViewportIndex != 0;

                if (bindless || counted || mirrorClamp12 || shaderOutputLayer || shaderOutputViewportIndex)
                {
                    indexing12 = new VkPhysicalDeviceVulkan12Features
                    {
                        SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES,
                        SamplerMirrorClampToEdge = mirrorClamp12 ? 1u : 0u,
                        DrawIndirectCount = counted ? 1u : 0u,
                        DescriptorIndexing = bindless && indexing12.DescriptorIndexing != 0 ? 1u : 0u,
                        SampledImageNonUniform = bindless ? 1u : 0u,
                        RuntimeDescriptorArray = bindless ? 1u : 0u,
                        PartiallyBound = partiallyBound ? 1u : 0u,
                        SampledImageUpdate = updateAfterBind ? 1u : 0u,
                        VariableCount = variableCount ? 1u : 0u,
                        UpdateUnused = updateUnused ? 1u : 0u,
                        ShaderOutputViewportIndex = shaderOutputViewportIndex ? 1u : 0u,
                        ShaderOutputLayer = shaderOutputLayer ? 1u : 0u
                    };
                    deviceCreatePNext = &indexing12;
                    supportsMirrorClamp = mirrorClamp12;
                }
            }
            else
            {
                if (deviceExtensions.Contains(VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME))
                {
                    enabledDeviceExts.Add(VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME);
                    supportsMirrorClamp = true;
                }
                if (hasViewportIndexLayerExt)
                {
                    enabledDeviceExts.Add(VK_EXT_SHADER_VIEWPORT_INDEX_LAYER_EXTENSION_NAME);
                    shaderOutputLayer = true;
                    shaderOutputViewportIndex = true;
                }
                if (!options.DisableDrawIndirectCount && hasDrawIndirectCountExt &&
                    enabledFeatures.MultiDrawIndirect != 0 && selectedProps.Limits.MaxDrawIndirectCount > 1)
                {
                    enabledDeviceExts.Add(VK_KHR_DRAW_INDIRECT_COUNT_EXTENSION_NAME);
                    counted = true;
                }
                if (!options.DisableBindlessTextures && hasDescriptorIndexingExt && inst.GetPhysicalDeviceFeatures2 != null)
                {
                    var query = new VkPhysicalDeviceFeatures2 { SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, PNext = &indexingExt };
                    inst.GetPhysicalDeviceFeatures2(physicalDevice, &query);
                    bindless = enabledFeatures.ShaderSampledImageArrayDynamicIndexing != 0 &&
                        indexingExt.ShaderSampledImageArrayNonUniformIndexing != 0 &&
                        indexingExt.RuntimeDescriptorArray != 0;
                    if (bindless)
                    {
                        partiallyBound = !options.DisablePartiallyBoundDescriptors && indexingExt.DescriptorBindingPartiallyBound != 0;
                        updateAfterBind = !options.DisableUpdateAfterBindDescriptors && indexingExt.DescriptorBindingSampledImageUpdateAfterBind != 0;
                        variableCount = indexingExt.DescriptorBindingVariableDescriptorCount != 0;
                        bool updateUnused = indexingExt.DescriptorBindingUpdateUnusedWhilePending != 0;
                        if (deviceExtensions.Contains(VK_KHR_MAINTENANCE_3_EXTENSION_NAME))
                        {
                            enabledDeviceExts.Add(VK_KHR_MAINTENANCE_3_EXTENSION_NAME);
                        }
                        enabledDeviceExts.Add(VK_EXT_DESCRIPTOR_INDEXING_EXTENSION_NAME);
                        indexingExt = new VkPhysicalDeviceDescriptorIndexingFeatures
                        {
                            SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_FEATURES,
                            ShaderSampledImageArrayNonUniformIndexing = 1u,
                            RuntimeDescriptorArray = 1u,
                            DescriptorBindingPartiallyBound = partiallyBound ? 1u : 0u,
                            DescriptorBindingSampledImageUpdateAfterBind = updateAfterBind ? 1u : 0u,
                            DescriptorBindingVariableDescriptorCount = variableCount ? 1u : 0u,
                            DescriptorBindingUpdateUnusedWhilePending = updateUnused ? 1u : 0u
                        };
                        deviceCreatePNext = &indexingExt;
                    }
                }
            }

            if (hasPortabilitySubset)
            {
                if (inst.GetPhysicalDeviceProperties2 != null)
                {
                    var pProps2 = new VkPhysicalDeviceProperties2
                    {
                        SType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,
                        PNext = &portabilityProps
                    };
                    inst.GetPhysicalDeviceProperties2(physicalDevice, &pProps2);
                    minVertexInputBindingStrideAlignment = Math.Max(1u, portabilityProps.MinVertexInputBindingStrideAlignment);
                }
                if (inst.GetPhysicalDeviceFeatures2 != null)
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
                    portabilityFeatures.PNext = deviceCreatePNext;
                    deviceCreatePNext = &portabilityFeatures;
                }
            }

            if (!options.DisableZeroCopyPresentation)
            {
                void AddDevExtIfPresent(string extName)
                {
                    if (deviceExtensions.Contains(extName) && !enabledDeviceExts.Contains(extName))
                    {
                        enabledDeviceExts.Add(extName);
                    }
                }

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
                QueueCreateInfoCount = 1,
                PQueueCreateInfos = &queueInfo,
                EnabledExtensionCount = (uint)enabledDeviceExts.Count,
                PpEnabledExtensionNames = ppDevExts,
                PEnabledFeatures = &enabledFeatures
            };

            CheckResult(inst.CreateDevice(physicalDevice, &deviceInfo, null, &device), "vkCreateDevice");
            dev = new DeviceDispatch(inst.GetDeviceProcAddr, device);

            nint queue = 0;
            dev.GetDeviceQueue(device, queueFamilyIndex, 0, &queue);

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
                CommandBufferCount = VulkanContext.CommandRingSlots
            };
            var commandBuffers = new nint[VulkanContext.CommandRingSlots];
            fixed (nint* pCmds = commandBuffers)
            {
                CheckResult(dev.AllocateCommandBuffers(device, &cmdAllocInfo, pCmds), "vkAllocateCommandBuffers");
            }

            var fenceInfo = new VkFenceCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO
            };
            for (int i = 0; i < VulkanContext.CommandRingSlots; i++)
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
                minVertexInputBindingStrideAlignment);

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
                targetApiVersion,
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
                pipelineDiskHub)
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
