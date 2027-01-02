using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Minimal, zero-dependency Vulkan 1.1-1.4 native loader, ABI structs, constants, and
/// per-instance / per-device function-pointer dispatch tables.
/// Loads the platform Vulkan loader dynamically via <see cref="NativeLibrary.TryLoad"/>.
/// </summary>
internal static unsafe class VulkanApi
{
    internal static uint MakeApiVersion(uint variant, uint major, uint minor, uint patch) =>
        (variant << 29) | (major << 22) | (minor << 12) | patch;

    internal static uint ApiVersionMajor(uint version) => (version >> 22) & 0x7Fu;
    internal static uint ApiVersionMinor(uint version) => (version >> 12) & 0x3FFu;
    internal static uint ApiVersionPatch(uint version) => version & 0xFFFu;

    internal static readonly uint VK_API_VERSION_1_0 = MakeApiVersion(0, 1, 0, 0);
    internal static readonly uint VK_API_VERSION_1_1 = MakeApiVersion(0, 1, 1, 0);
    internal static readonly uint VK_API_VERSION_1_2 = MakeApiVersion(0, 1, 2, 0);
    internal static readonly uint VK_API_VERSION_1_3 = MakeApiVersion(0, 1, 3, 0);
    internal static readonly uint VK_API_VERSION_1_4 = MakeApiVersion(0, 1, 4, 0);

    internal const uint VK_TRUE = 1;
    internal const uint VK_FALSE = 0;
    internal const uint VK_QUEUE_FAMILY_IGNORED = ~0u;
    internal const uint VK_SUBPASS_EXTERNAL = ~0u;
    internal const uint VK_REMAINING_MIP_LEVELS = ~0u;
    internal const uint VK_REMAINING_ARRAY_LAYERS = ~0u;
    internal const ulong VK_WHOLE_SIZE = ~0UL;
    internal const float VK_LOD_CLAMP_NONE = 1000.0f;

    // VkResult
    internal const int VK_SUCCESS = 0;
    internal const int VK_NOT_READY = 1;
    internal const int VK_TIMEOUT = 2;
    internal const int VK_INCOMPLETE = 5;
    internal const int VK_ERROR_OUT_OF_HOST_MEMORY = -1;
    internal const int VK_ERROR_OUT_OF_DEVICE_MEMORY = -2;
    internal const int VK_ERROR_INITIALIZATION_FAILED = -3;
    internal const int VK_ERROR_DEVICE_LOST = -4;
    internal const int VK_ERROR_MEMORY_MAP_FAILED = -5;
    internal const int VK_ERROR_LAYER_NOT_PRESENT = -6;
    internal const int VK_ERROR_EXTENSION_NOT_PRESENT = -7;
    internal const int VK_ERROR_FEATURE_NOT_PRESENT = -8;
    internal const int VK_ERROR_INCOMPATIBLE_DRIVER = -9;
    internal const int VK_ERROR_FORMAT_NOT_SUPPORTED = -11;
    internal const int VK_ERROR_FRAGMENTED_POOL = -12;
    internal const int VK_ERROR_OUT_OF_POOL_MEMORY = -1000069000;
    internal const int VK_PIPELINE_COMPILE_REQUIRED = 1000297000;

    // VkStructureType
    internal const uint VK_STRUCTURE_TYPE_APPLICATION_INFO = 0;
    internal const uint VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO = 1;
    internal const uint VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO = 2;
    internal const uint VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO = 3;
    internal const uint VK_STRUCTURE_TYPE_SUBMIT_INFO = 4;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO = 5;
    internal const uint VK_STRUCTURE_TYPE_MAPPED_MEMORY_RANGE = 6;
    internal const uint VK_STRUCTURE_TYPE_FENCE_CREATE_INFO = 8;
    internal const uint VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO = 11;
    internal const uint VK_QUERY_TYPE_TIMESTAMP = 2;
    internal const uint VK_QUERY_RESULT_64_BIT = 1;
    internal const uint VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO = 12;
    internal const uint VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO = 13;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO = 14;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO = 15;
    internal const uint VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO = 16;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO = 17;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO = 18;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO = 19;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO = 20;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_TESSELLATION_STATE_CREATE_INFO = 21;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO = 22;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO = 23;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO = 24;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO = 25;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO = 26;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO = 27;
    internal const uint VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO = 28;
    internal const uint VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO = 29;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO = 30;
    internal const uint VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO = 31;
    internal const uint VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO = 32;
    internal const uint VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO = 33;
    internal const uint VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO = 34;
    internal const uint VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET = 35;
    internal const uint VK_STRUCTURE_TYPE_COPY_DESCRIPTOR_SET = 36;
    internal const uint VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO = 37;
    internal const uint VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO = 38;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO = 39;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO = 40;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO = 42;
    internal const uint VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO = 43;
    internal const uint VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER = 44;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER = 45;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_BARRIER = 46;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO = 9;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO = 41;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES = 51;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_PROPERTIES = 52;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES = 53;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_PROPERTIES = 54;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_4_FEATURES = 55;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_4_PROPERTIES = 56;
    internal const uint VK_STRUCTURE_TYPE_RENDERING_INFO = 1000044000;
    internal const uint VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO = 1000044001;
    internal const uint VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO = 1000044002;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_FEATURES = 1000044003;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2 = 1000059000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2 = 1000059001;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_FORMAT_PROPERTIES_2 = 1000059003;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_IMAGE_FORMAT_INFO_2 = 1000059004;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PROPERTIES_2 = 1000059006;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_FLAGS_INFO = 1000060000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_IMAGE_FORMAT_INFO = 1000071000;
    internal const uint VK_STRUCTURE_TYPE_EXTERNAL_IMAGE_FORMAT_PROPERTIES = 1000071001;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES = 1000071004;
    internal const uint VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO = 1000072001;
    internal const uint VK_STRUCTURE_TYPE_EXPORT_MEMORY_ALLOCATE_INFO = 1000072002;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_GET_WIN32_HANDLE_INFO_KHR = 1000073003;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_GET_FD_INFO_KHR = 1000074002;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_SEMAPHORE_INFO = 1000076000;
    internal const uint VK_STRUCTURE_TYPE_EXTERNAL_SEMAPHORE_PROPERTIES = 1000076001;
    internal const uint VK_STRUCTURE_TYPE_EXPORT_SEMAPHORE_CREATE_INFO = 1000077000;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_GET_WIN32_HANDLE_INFO_KHR = 1000078003;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_GET_FD_INFO_KHR = 1000079001;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PUSH_DESCRIPTOR_PROPERTIES = 1000080000;
    internal const uint VK_STRUCTURE_TYPE_DESCRIPTOR_UPDATE_TEMPLATE_CREATE_INFO = 1000085000;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_DEDICATED_REQUIREMENTS = 1000127000;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO = 1000127001;
    internal const uint VK_STRUCTURE_TYPE_BUFFER_MEMORY_REQUIREMENTS_INFO_2 = 1000146000;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_MEMORY_REQUIREMENTS_INFO_2 = 1000146001;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_REQUIREMENTS_2 = 1000146003;
    internal const uint VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_BINDING_FLAGS_CREATE_INFO = 1000161000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_FEATURES = 1000161001;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DESCRIPTOR_INDEXING_PROPERTIES = 1000161002;
    internal const uint VK_STRUCTURE_TYPE_DESCRIPTOR_SET_VARIABLE_DESCRIPTOR_COUNT_ALLOCATE_INFO = 1000161003;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PORTABILITY_SUBSET_FEATURES_KHR = 1000163000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PORTABILITY_SUBSET_PROPERTIES_KHR = 1000163001;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_TIMELINE_SEMAPHORE_FEATURES = 1000207000;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO = 1000207002;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO = 1000207004;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO = 1000207005;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SCALAR_BLOCK_LAYOUT_FEATURES = 1000221000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_BUDGET_PROPERTIES_EXT = 1000237000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_MEMORY_PRIORITY_FEATURES_EXT = 1000238000;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_PRIORITY_ALLOCATE_INFO_EXT = 1000238001;
    internal const uint VK_STRUCTURE_TYPE_BUFFER_DEVICE_ADDRESS_INFO = 1000244001;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_BUFFER_DEVICE_ADDRESS_FEATURES = 1000257000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_HOST_QUERY_RESET_FEATURES = 1000261000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_FEATURES_EXT = 1000267000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_DEMOTE_TO_HELPER_INVOCATION_FEATURES = 1000276000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ROBUSTNESS_2_FEATURES_EXT = 1000286000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_CUSTOM_BORDER_COLOR_FEATURES_EXT = 1000287002;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PIPELINE_CREATION_CACHE_CONTROL_FEATURES = 1000297000;
    internal const uint VK_STRUCTURE_TYPE_MEMORY_BARRIER_2 = 1000314000;
    internal const uint VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2 = 1000314001;
    internal const uint VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2 = 1000314002;
    internal const uint VK_STRUCTURE_TYPE_DEPENDENCY_INFO = 1000314003;
    internal const uint VK_STRUCTURE_TYPE_SUBMIT_INFO_2 = 1000314004;
    internal const uint VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO = 1000314005;
    internal const uint VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO = 1000314006;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES = 1000314007;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_2_FEATURES_EXT = 1000377000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PAGEABLE_DEVICE_LOCAL_MEMORY_FEATURES_EXT = 1000412000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTENDED_DYNAMIC_STATE_3_FEATURES_EXT = 1000455000;
    internal const uint VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_FEATURES_EXT = 1000499000;

    // Instance flags & extension names
    internal const uint VK_INSTANCE_CREATE_ENUMERATE_PORTABILITY_BIT_KHR = 0x00000001;
    internal const string VK_KHR_PORTABILITY_ENUMERATION_EXTENSION_NAME = "VK_KHR_portability_enumeration";
    internal const string VK_KHR_PORTABILITY_SUBSET_EXTENSION_NAME = "VK_KHR_portability_subset";
    internal const string VK_KHR_SAMPLER_MIRROR_CLAMP_TO_EDGE_EXTENSION_NAME = "VK_KHR_sampler_mirror_clamp_to_edge";
    internal const string VK_KHR_GET_PHYSICAL_DEVICE_PROPERTIES_2_EXTENSION_NAME = "VK_KHR_get_physical_device_properties2";
    internal const string VK_KHR_EXTERNAL_MEMORY_CAPABILITIES_EXTENSION_NAME = "VK_KHR_external_memory_capabilities";
    internal const string VK_KHR_EXTERNAL_SEMAPHORE_CAPABILITIES_EXTENSION_NAME = "VK_KHR_external_semaphore_capabilities";
    internal const string VK_KHR_EXTERNAL_MEMORY_EXTENSION_NAME = "VK_KHR_external_memory";
    internal const string VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME = "VK_KHR_external_memory_fd";
    internal const string VK_KHR_EXTERNAL_MEMORY_WIN32_EXTENSION_NAME = "VK_KHR_external_memory_win32";
    internal const string VK_EXT_EXTERNAL_MEMORY_DMA_BUF_EXTENSION_NAME = "VK_EXT_external_memory_dma_buf";
    internal const string VK_KHR_EXTERNAL_SEMAPHORE_EXTENSION_NAME = "VK_KHR_external_semaphore";
    internal const string VK_KHR_EXTERNAL_SEMAPHORE_FD_EXTENSION_NAME = "VK_KHR_external_semaphore_fd";
    internal const string VK_KHR_EXTERNAL_SEMAPHORE_WIN32_EXTENSION_NAME = "VK_KHR_external_semaphore_win32";
    internal const string VK_KHR_DEDICATED_ALLOCATION_EXTENSION_NAME = "VK_KHR_dedicated_allocation";
    internal const string VK_KHR_GET_MEMORY_REQUIREMENTS_2_EXTENSION_NAME = "VK_KHR_get_memory_requirements2";
    internal const string VK_KHR_MAINTENANCE_1_EXTENSION_NAME = "VK_KHR_maintenance1";
    internal const string VK_KHR_MAINTENANCE_3_EXTENSION_NAME = "VK_KHR_maintenance3";
    internal const string VK_KHR_CREATE_RENDERPASS_2_EXTENSION_NAME = "VK_KHR_create_renderpass2";
    internal const string VK_KHR_DEPTH_STENCIL_RESOLVE_EXTENSION_NAME = "VK_KHR_depth_stencil_resolve";
    internal const string VK_KHR_DYNAMIC_RENDERING_EXTENSION_NAME = "VK_KHR_dynamic_rendering";
    internal const string VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME = "VK_KHR_synchronization2";
    internal const string VK_KHR_TIMELINE_SEMAPHORE_EXTENSION_NAME = "VK_KHR_timeline_semaphore";
    internal const string VK_KHR_BUFFER_DEVICE_ADDRESS_EXTENSION_NAME = "VK_KHR_buffer_device_address";
    internal const string VK_KHR_PUSH_DESCRIPTOR_EXTENSION_NAME = "VK_KHR_push_descriptor";
    internal const string VK_KHR_DESCRIPTOR_UPDATE_TEMPLATE_EXTENSION_NAME = "VK_KHR_descriptor_update_template";
    internal const string VK_EXT_DESCRIPTOR_INDEXING_EXTENSION_NAME = "VK_EXT_descriptor_indexing";
    internal const string VK_KHR_DRAW_INDIRECT_COUNT_EXTENSION_NAME = "VK_KHR_draw_indirect_count";
    internal const string VK_EXT_SHADER_VIEWPORT_INDEX_LAYER_EXTENSION_NAME = "VK_EXT_shader_viewport_index_layer";
    internal const string VK_EXT_SCALAR_BLOCK_LAYOUT_EXTENSION_NAME = "VK_EXT_scalar_block_layout";
    internal const string VK_EXT_HOST_QUERY_RESET_EXTENSION_NAME = "VK_EXT_host_query_reset";
    internal const string VK_EXT_SHADER_DEMOTE_TO_HELPER_INVOCATION_EXTENSION_NAME = "VK_EXT_shader_demote_to_helper_invocation";
    internal const string VK_EXT_PIPELINE_CREATION_CACHE_CONTROL_EXTENSION_NAME = "VK_EXT_pipeline_creation_cache_control";
    internal const string VK_EXT_MEMORY_BUDGET_EXTENSION_NAME = "VK_EXT_memory_budget";
    internal const string VK_EXT_MEMORY_PRIORITY_EXTENSION_NAME = "VK_EXT_memory_priority";
    internal const string VK_EXT_PAGEABLE_DEVICE_LOCAL_MEMORY_EXTENSION_NAME = "VK_EXT_pageable_device_local_memory";
    internal const string VK_EXT_EXTENDED_DYNAMIC_STATE_EXTENSION_NAME = "VK_EXT_extended_dynamic_state";
    internal const string VK_EXT_EXTENDED_DYNAMIC_STATE_2_EXTENSION_NAME = "VK_EXT_extended_dynamic_state2";
    internal const string VK_EXT_EXTENDED_DYNAMIC_STATE_3_EXTENSION_NAME = "VK_EXT_extended_dynamic_state3";
    internal const string VK_EXT_ROBUSTNESS_2_EXTENSION_NAME = "VK_EXT_robustness2";
    internal const string VK_KHR_ROBUSTNESS_2_EXTENSION_NAME = "VK_KHR_robustness2";
    internal const string VK_EXT_CUSTOM_BORDER_COLOR_EXTENSION_NAME = "VK_EXT_custom_border_color";
    internal const string VK_EXT_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_EXTENSION_NAME = "VK_EXT_dynamic_rendering_unused_attachments";

    // External memory & external semaphore handle/feature flags
    internal const uint VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT = 0x00000001;
    internal const uint VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT = 0x00000002;
    internal const uint VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_KMT_BIT = 0x00000004;
    internal const uint VK_EXTERNAL_MEMORY_HANDLE_TYPE_DMA_BUF_BIT_EXT = 0x00000200;

    internal const uint VK_EXTERNAL_MEMORY_FEATURE_DEDICATED_ONLY_BIT = 0x00000001;
    internal const uint VK_EXTERNAL_MEMORY_FEATURE_EXPORTABLE_BIT = 0x00000002;
    internal const uint VK_EXTERNAL_MEMORY_FEATURE_IMPORTABLE_BIT = 0x00000004;

    internal const uint VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT = 0x00000001;
    internal const uint VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_WIN32_BIT = 0x00000002;
    internal const uint VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_WIN32_KMT_BIT = 0x00000004;
    internal const uint VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_SYNC_FD_BIT = 0x00000010;

    internal const uint VK_EXTERNAL_SEMAPHORE_FEATURE_EXPORTABLE_BIT = 0x00000001;
    internal const uint VK_EXTERNAL_SEMAPHORE_FEATURE_IMPORTABLE_BIT = 0x00000002;

    // VkPhysicalDeviceType
    internal const uint VK_PHYSICAL_DEVICE_TYPE_OTHER = 0;
    internal const uint VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU = 1;
    internal const uint VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU = 2;
    internal const uint VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU = 3;
    internal const uint VK_PHYSICAL_DEVICE_TYPE_CPU = 4;

    // VkQueueFlagBits
    internal const uint VK_QUEUE_GRAPHICS_BIT = 0x00000001;
    internal const uint VK_QUEUE_COMPUTE_BIT = 0x00000002;
    internal const uint VK_QUEUE_TRANSFER_BIT = 0x00000004;

    internal const uint VK_MEMORY_HEAP_DEVICE_LOCAL_BIT = 0x00000001;

    // VkMemoryPropertyFlagBits
    internal const uint VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT = 0x00000001;
    internal const uint VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT = 0x00000002;
    internal const uint VK_MEMORY_PROPERTY_HOST_COHERENT_BIT = 0x00000004;
    internal const uint VK_MEMORY_PROPERTY_HOST_CACHED_BIT = 0x00000008;
    internal const uint VK_MEMORY_PROPERTY_DEVICE_COHERENT_BIT_AMD = 0x00000040;
    internal const uint VK_MEMORY_PROPERTY_DEVICE_UNCACHED_BIT_AMD = 0x00000080;

    internal const uint VK_MEMORY_ALLOCATE_DEVICE_ADDRESS_BIT = 0x00000002;

    // VkFormat
    internal const uint VK_FORMAT_UNDEFINED = 0;
    internal const uint VK_FORMAT_R4G4B4A4_UNORM_PACK16 = 2;
    internal const uint VK_FORMAT_B4G4R4A4_UNORM_PACK16 = 3;
    internal const uint VK_FORMAT_R5G6B5_UNORM_PACK16 = 4;
    internal const uint VK_FORMAT_R8_UNORM = 9;
    internal const uint VK_FORMAT_R8G8_UNORM = 16;
    internal const uint VK_FORMAT_R8G8B8A8_UNORM = 37;
    internal const uint VK_FORMAT_R8G8B8A8_SRGB = 43;
    internal const uint VK_FORMAT_B8G8R8A8_UNORM = 44;
    internal const uint VK_FORMAT_B8G8R8A8_SRGB = 50;
    internal const uint VK_FORMAT_R16_UNORM = 70;
    internal const uint VK_FORMAT_R16_SFLOAT = 76;
    internal const uint VK_FORMAT_R16G16_SFLOAT = 83;
    internal const uint VK_FORMAT_R16G16B16A16_SFLOAT = 97;
    internal const uint VK_FORMAT_R32_UINT = 98;
    internal const uint VK_FORMAT_R32_SINT = 99;
    internal const uint VK_FORMAT_R32_SFLOAT = 100;
    internal const uint VK_FORMAT_R32G32_UINT = 101;
    internal const uint VK_FORMAT_R32G32_SINT = 102;
    internal const uint VK_FORMAT_R32G32_SFLOAT = 103;
    internal const uint VK_FORMAT_R32G32B32_UINT = 104;
    internal const uint VK_FORMAT_R32G32B32_SINT = 105;
    internal const uint VK_FORMAT_R32G32B32_SFLOAT = 106;
    internal const uint VK_FORMAT_R32G32B32A32_UINT = 107;
    internal const uint VK_FORMAT_R32G32B32A32_SINT = 108;
    internal const uint VK_FORMAT_R32G32B32A32_SFLOAT = 109;
    internal const uint VK_FORMAT_B10G11R11_UFLOAT_PACK32 = 122;
    internal const uint VK_FORMAT_D32_SFLOAT = 126;
    internal const uint VK_FORMAT_D24_UNORM_S8_UINT = 129;
    internal const uint VK_FORMAT_D32_SFLOAT_S8_UINT = 130;
    internal const uint VK_FORMAT_BC1_RGBA_UNORM_BLOCK = 133;
    internal const uint VK_FORMAT_BC1_RGBA_SRGB_BLOCK = 134;
    internal const uint VK_FORMAT_BC2_UNORM_BLOCK = 135;
    internal const uint VK_FORMAT_BC2_SRGB_BLOCK = 136;
    internal const uint VK_FORMAT_BC3_UNORM_BLOCK = 137;
    internal const uint VK_FORMAT_BC3_SRGB_BLOCK = 138;
    internal const uint VK_FORMAT_BC4_UNORM_BLOCK = 139;
    internal const uint VK_FORMAT_BC5_UNORM_BLOCK = 141;
    internal const uint VK_FORMAT_BC6H_UFLOAT_BLOCK = 143;
    internal const uint VK_FORMAT_BC7_UNORM_BLOCK = 145;
    internal const uint VK_FORMAT_BC7_SRGB_BLOCK = 146;
    internal const uint VK_FORMAT_ETC2_R8G8B8_UNORM_BLOCK = 147;
    internal const uint VK_FORMAT_ETC2_R8G8B8_SRGB_BLOCK = 148;
    internal const uint VK_FORMAT_ETC2_R8G8B8A1_UNORM_BLOCK = 149;
    internal const uint VK_FORMAT_ETC2_R8G8B8A1_SRGB_BLOCK = 150;
    internal const uint VK_FORMAT_ETC2_R8G8B8A8_UNORM_BLOCK = 151;
    internal const uint VK_FORMAT_ETC2_R8G8B8A8_SRGB_BLOCK = 152;
    internal const uint VK_FORMAT_EAC_R11_UNORM_BLOCK = 153;
    internal const uint VK_FORMAT_EAC_R11_SNORM_BLOCK = 154;
    internal const uint VK_FORMAT_EAC_R11G11_UNORM_BLOCK = 155;
    internal const uint VK_FORMAT_EAC_R11G11_SNORM_BLOCK = 156;
    internal const uint VK_FORMAT_ASTC_4x4_UNORM_BLOCK = 157;
    internal const uint VK_FORMAT_ASTC_4x4_SRGB_BLOCK = 158;
    internal const uint VK_FORMAT_ASTC_5x5_UNORM_BLOCK = 161;
    internal const uint VK_FORMAT_ASTC_5x5_SRGB_BLOCK = 162;
    internal const uint VK_FORMAT_ASTC_6x6_UNORM_BLOCK = 165;
    internal const uint VK_FORMAT_ASTC_6x6_SRGB_BLOCK = 166;
    internal const uint VK_FORMAT_ASTC_8x8_UNORM_BLOCK = 171;
    internal const uint VK_FORMAT_ASTC_8x8_SRGB_BLOCK = 172;
    internal const uint VK_FORMAT_ASTC_10x10_UNORM_BLOCK = 179;
    internal const uint VK_FORMAT_ASTC_10x10_SRGB_BLOCK = 180;
    internal const uint VK_FORMAT_ASTC_12x12_UNORM_BLOCK = 183;
    internal const uint VK_FORMAT_ASTC_12x12_SRGB_BLOCK = 184;

    // VkFormatFeatureFlagBits
    internal const uint VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT = 0x00000001;
    internal const uint VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT = 0x00000002;
    internal const uint VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT = 0x00000080;
    internal const uint VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BLEND_BIT = 0x00000100;
    internal const uint VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT = 0x00000200;
    internal const uint VK_FORMAT_FEATURE_BLIT_SRC_BIT = 0x00000400;
    internal const uint VK_FORMAT_FEATURE_BLIT_DST_BIT = 0x00000800;
    internal const uint VK_FORMAT_FEATURE_SAMPLED_IMAGE_FILTER_LINEAR_BIT = 0x00001000;
    internal const uint VK_FORMAT_FEATURE_TRANSFER_SRC_BIT = 0x00004000;
    internal const uint VK_FORMAT_FEATURE_TRANSFER_DST_BIT = 0x00008000;

    // VkImageType / VkImageViewType / VkImageTiling / VkImageCreateFlagBits
    internal const uint VK_IMAGE_TYPE_1D = 0;
    internal const uint VK_IMAGE_TYPE_2D = 1;
    internal const uint VK_IMAGE_TYPE_3D = 2;

    internal const uint VK_IMAGE_VIEW_TYPE_1D = 0;
    internal const uint VK_IMAGE_VIEW_TYPE_2D = 1;
    internal const uint VK_IMAGE_VIEW_TYPE_3D = 2;
    internal const uint VK_IMAGE_VIEW_TYPE_CUBE = 3;
    internal const uint VK_IMAGE_VIEW_TYPE_1D_ARRAY = 4;
    internal const uint VK_IMAGE_VIEW_TYPE_2D_ARRAY = 5;
    internal const uint VK_IMAGE_VIEW_TYPE_CUBE_ARRAY = 6;

    internal const uint VK_IMAGE_TILING_OPTIMAL = 0;
    internal const uint VK_IMAGE_TILING_LINEAR = 1;

    internal const uint VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT = 0x00000008;
    internal const uint VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT = 0x00000010;
    internal const uint VK_IMAGE_CREATE_2D_ARRAY_COMPATIBLE_BIT = 0x00000020;

    // VkImageUsageFlagBits
    internal const uint VK_IMAGE_USAGE_TRANSFER_SRC_BIT = 0x00000001;
    internal const uint VK_IMAGE_USAGE_TRANSFER_DST_BIT = 0x00000002;
    internal const uint VK_IMAGE_USAGE_SAMPLED_BIT = 0x00000004;
    internal const uint VK_IMAGE_USAGE_STORAGE_BIT = 0x00000008;
    internal const uint VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT = 0x00000010;
    internal const uint VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT = 0x00000020;

    // VkImageAspectFlagBits
    internal const uint VK_IMAGE_ASPECT_COLOR_BIT = 0x00000001;
    internal const uint VK_IMAGE_ASPECT_DEPTH_BIT = 0x00000002;
    internal const uint VK_IMAGE_ASPECT_STENCIL_BIT = 0x00000004;

    // VkImageLayout
    internal const uint VK_IMAGE_LAYOUT_UNDEFINED = 0;
    internal const uint VK_IMAGE_LAYOUT_GENERAL = 1;
    internal const uint VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL = 2;
    internal const uint VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL = 3;
    internal const uint VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL = 4;
    internal const uint VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL = 5;
    internal const uint VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL = 6;
    internal const uint VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL = 7;

    // VkComponentSwizzle
    internal const uint VK_COMPONENT_SWIZZLE_IDENTITY = 0;
    internal const uint VK_COMPONENT_SWIZZLE_ZERO = 1;
    internal const uint VK_COMPONENT_SWIZZLE_ONE = 2;
    internal const uint VK_COMPONENT_SWIZZLE_R = 3;
    internal const uint VK_COMPONENT_SWIZZLE_G = 4;
    internal const uint VK_COMPONENT_SWIZZLE_B = 5;
    internal const uint VK_COMPONENT_SWIZZLE_A = 6;

    // VkBufferUsageFlagBits
    internal const uint VK_BUFFER_USAGE_TRANSFER_SRC_BIT = 0x00000001;
    internal const uint VK_BUFFER_USAGE_TRANSFER_DST_BIT = 0x00000002;
    internal const uint VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT = 0x00000004;
    internal const uint VK_BUFFER_USAGE_STORAGE_TEXEL_BUFFER_BIT = 0x00000008;
    internal const uint VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT = 0x00000010;
    internal const uint VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT = 0x00000100;
    internal const uint VK_BUFFER_USAGE_STORAGE_BUFFER_BIT = 0x00000020;
    internal const uint VK_BUFFER_USAGE_INDEX_BUFFER_BIT = 0x00000040;
    internal const uint VK_BUFFER_USAGE_VERTEX_BUFFER_BIT = 0x00000080;
    internal const uint VK_BUFFER_USAGE_SHADER_DEVICE_ADDRESS_BIT = 0x00020000;

    // VkSharingMode
    internal const uint VK_SHARING_MODE_EXCLUSIVE = 0;
    internal const uint VK_SHARING_MODE_CONCURRENT = 1;

    // VkSampleCountFlagBits
    internal const uint VK_SAMPLE_COUNT_1_BIT = 0x00000001;
    internal const uint VK_SAMPLE_COUNT_2_BIT = 0x00000002;
    internal const uint VK_SAMPLE_COUNT_4_BIT = 0x00000004;
    internal const uint VK_SAMPLE_COUNT_8_BIT = 0x00000008;
    internal const uint VK_SAMPLE_COUNT_16_BIT = 0x00000010;

    // VkShaderStageFlagBits
    internal const uint VK_SHADER_STAGE_VERTEX_BIT = 0x00000001;
    internal const uint VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT = 0x00000002;
    internal const uint VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT = 0x00000004;
    internal const uint VK_SHADER_STAGE_GEOMETRY_BIT = 0x00000008;
    internal const uint VK_SHADER_STAGE_FRAGMENT_BIT = 0x00000010;
    internal const uint VK_SHADER_STAGE_COMPUTE_BIT = 0x00000020;
    internal const uint VK_SHADER_STAGE_ALL_GRAPHICS = 0x0000001F;
    internal const uint VK_SHADER_STAGE_ALL = 0x7FFFFFFF;

    // VkDescriptorType
    internal const uint VK_DESCRIPTOR_TYPE_SAMPLER = 0;
    internal const uint VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER = 1;
    internal const uint VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE = 2;
    internal const uint VK_DESCRIPTOR_TYPE_STORAGE_IMAGE = 3;
    internal const uint VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER = 4;
    internal const uint VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER = 5;
    internal const uint VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER = 6;
    internal const uint VK_DESCRIPTOR_TYPE_STORAGE_BUFFER = 7;
    internal const uint VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC = 8;
    internal const uint VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC = 9;

    // VkDescriptorPoolCreateFlagBits / VkDescriptorSetLayoutCreateFlagBits / VkDescriptorBindingFlagBits
    internal const uint VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT = 0x00000001;
    internal const uint VK_DESCRIPTOR_POOL_CREATE_UPDATE_AFTER_BIND_BIT = 0x00000002;
    internal const uint VK_DESCRIPTOR_SET_LAYOUT_CREATE_PUSH_DESCRIPTOR_BIT = 0x00000001;
    internal const uint VK_DESCRIPTOR_SET_LAYOUT_CREATE_UPDATE_AFTER_BIND_POOL_BIT = 0x00000002;
    internal const uint VK_DESCRIPTOR_BINDING_UPDATE_AFTER_BIND_BIT = 0x00000001;
    internal const uint VK_DESCRIPTOR_BINDING_UPDATE_UNUSED_WHILE_PENDING_BIT = 0x00000002;
    internal const uint VK_DESCRIPTOR_BINDING_PARTIALLY_BOUND_BIT = 0x00000004;
    internal const uint VK_DESCRIPTOR_BINDING_VARIABLE_DESCRIPTOR_COUNT_BIT = 0x00000008;
    internal const uint VK_DESCRIPTOR_UPDATE_TEMPLATE_TYPE_DESCRIPTOR_SET = 0;
    internal const uint VK_DESCRIPTOR_UPDATE_TEMPLATE_TYPE_PUSH_DESCRIPTORS = 1;
    internal const uint VK_PIPELINE_CREATE_FAIL_ON_PIPELINE_COMPILE_REQUIRED_BIT = 0x00000100;

    // VkPipelineBindPoint
    internal const uint VK_PIPELINE_BIND_POINT_GRAPHICS = 0;
    internal const uint VK_PIPELINE_BIND_POINT_COMPUTE = 1;

    // VkVertexInputRate
    internal const uint VK_VERTEX_INPUT_RATE_VERTEX = 0;

    // VkPrimitiveTopology
    internal const uint VK_PRIMITIVE_TOPOLOGY_POINT_LIST = 0;
    internal const uint VK_PRIMITIVE_TOPOLOGY_LINE_LIST = 1;
    internal const uint VK_PRIMITIVE_TOPOLOGY_LINE_STRIP = 2;
    internal const uint VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST = 3;
    internal const uint VK_PRIMITIVE_TOPOLOGY_TRIANGLE_STRIP = 4;
    internal const uint VK_PRIMITIVE_TOPOLOGY_TRIANGLE_FAN = 5;
    internal const uint VK_PRIMITIVE_TOPOLOGY_PATCH_LIST = 10;

    // VkPolygonMode / VkCullModeFlagBits / VkFrontFace
    internal const uint VK_POLYGON_MODE_FILL = 0;
    internal const uint VK_POLYGON_MODE_LINE = 1;
    internal const uint VK_POLYGON_MODE_POINT = 2;
    internal const uint VK_CULL_MODE_NONE = 0;
    internal const uint VK_CULL_MODE_FRONT_BIT = 0x00000001;
    internal const uint VK_CULL_MODE_BACK_BIT = 0x00000002;
    internal const uint VK_FRONT_FACE_COUNTER_CLOCKWISE = 0;
    internal const uint VK_FRONT_FACE_CLOCKWISE = 1;

    // VkCompareOp
    internal const uint VK_COMPARE_OP_NEVER = 0;
    internal const uint VK_COMPARE_OP_LESS = 1;
    internal const uint VK_COMPARE_OP_EQUAL = 2;
    internal const uint VK_COMPARE_OP_LESS_OR_EQUAL = 3;
    internal const uint VK_COMPARE_OP_GREATER = 4;
    internal const uint VK_COMPARE_OP_NOT_EQUAL = 5;
    internal const uint VK_COMPARE_OP_GREATER_OR_EQUAL = 6;
    internal const uint VK_COMPARE_OP_ALWAYS = 7;

    // VkStencilOp
    internal const uint VK_STENCIL_OP_KEEP = 0;
    internal const uint VK_STENCIL_OP_ZERO = 1;
    internal const uint VK_STENCIL_OP_REPLACE = 2;
    internal const uint VK_STENCIL_OP_INCREMENT_AND_CLAMP = 3;
    internal const uint VK_STENCIL_OP_DECREMENT_AND_CLAMP = 4;
    internal const uint VK_STENCIL_OP_INVERT = 5;
    internal const uint VK_STENCIL_OP_INCREMENT_AND_WRAP = 6;
    internal const uint VK_STENCIL_OP_DECREMENT_AND_WRAP = 7;

    // VkStencilFaceFlagBits
    internal const uint VK_STENCIL_FACE_FRONT_AND_BACK = 0x00000003;

    // VkBlendFactor / VkBlendOp / VkColorComponentFlagBits
    internal const uint VK_BLEND_FACTOR_ZERO = 0;
    internal const uint VK_BLEND_FACTOR_ONE = 1;
    internal const uint VK_BLEND_FACTOR_SRC_COLOR = 2;
    internal const uint VK_BLEND_FACTOR_ONE_MINUS_SRC_COLOR = 3;
    internal const uint VK_BLEND_FACTOR_DST_COLOR = 4;
    internal const uint VK_BLEND_FACTOR_ONE_MINUS_DST_COLOR = 5;
    internal const uint VK_BLEND_FACTOR_SRC_ALPHA = 6;
    internal const uint VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA = 7;
    internal const uint VK_BLEND_FACTOR_DST_ALPHA = 8;
    internal const uint VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA = 9;
    internal const uint VK_BLEND_FACTOR_SRC_ALPHA_SATURATE = 14;

    internal const uint VK_BLEND_OP_ADD = 0;
    internal const uint VK_BLEND_OP_SUBTRACT = 1;
    internal const uint VK_BLEND_OP_REVERSE_SUBTRACT = 2;
    internal const uint VK_BLEND_OP_MIN = 3;
    internal const uint VK_BLEND_OP_MAX = 4;

    internal const uint VK_COLOR_COMPONENT_R_BIT = 0x00000001;
    internal const uint VK_COLOR_COMPONENT_G_BIT = 0x00000002;
    internal const uint VK_COLOR_COMPONENT_B_BIT = 0x00000004;
    internal const uint VK_COLOR_COMPONENT_A_BIT = 0x00000008;

    // VkDynamicState
    internal const uint VK_DYNAMIC_STATE_VIEWPORT = 0;
    internal const uint VK_DYNAMIC_STATE_SCISSOR = 1;
    internal const uint VK_DYNAMIC_STATE_DEPTH_BIAS = 3;
    internal const uint VK_DYNAMIC_STATE_STENCIL_REFERENCE = 8;
    internal const uint VK_DYNAMIC_STATE_CULL_MODE = 1000267000;
    internal const uint VK_DYNAMIC_STATE_FRONT_FACE = 1000267001;
    internal const uint VK_DYNAMIC_STATE_PRIMITIVE_TOPOLOGY = 1000267002;
    internal const uint VK_DYNAMIC_STATE_DEPTH_TEST_ENABLE = 1000267006;
    internal const uint VK_DYNAMIC_STATE_DEPTH_WRITE_ENABLE = 1000267007;
    internal const uint VK_DYNAMIC_STATE_DEPTH_COMPARE_OP = 1000267008;
    internal const uint VK_DYNAMIC_STATE_STENCIL_TEST_ENABLE = 1000267010;
    internal const uint VK_DYNAMIC_STATE_STENCIL_OP = 1000267011;
    internal const uint VK_DYNAMIC_STATE_RASTERIZER_DISCARD_ENABLE = 1000377001;
    internal const uint VK_DYNAMIC_STATE_DEPTH_BIAS_ENABLE = 1000377002;
    internal const uint VK_DYNAMIC_STATE_PRIMITIVE_RESTART_ENABLE = 1000377004;
    internal const uint VK_DYNAMIC_STATE_DEPTH_CLAMP_ENABLE_EXT = 1000455003;
    internal const uint VK_DYNAMIC_STATE_POLYGON_MODE_EXT = 1000455004;
    internal const uint VK_DYNAMIC_STATE_ALPHA_TO_COVERAGE_ENABLE_EXT = 1000455007;
    internal const uint VK_DYNAMIC_STATE_COLOR_BLEND_ENABLE_EXT = 1000455010;
    internal const uint VK_DYNAMIC_STATE_COLOR_BLEND_EQUATION_EXT = 1000455011;
    internal const uint VK_DYNAMIC_STATE_COLOR_WRITE_MASK_EXT = 1000455012;

    // VkFilter / VkSamplerMipmapMode / VkSamplerAddressMode / VkBorderColor
    internal const uint VK_FILTER_NEAREST = 0;
    internal const uint VK_FILTER_LINEAR = 1;
    internal const uint VK_SAMPLER_MIPMAP_MODE_NEAREST = 0;
    internal const uint VK_SAMPLER_MIPMAP_MODE_LINEAR = 1;
    internal const uint VK_SAMPLER_ADDRESS_MODE_REPEAT = 0;
    internal const uint VK_SAMPLER_ADDRESS_MODE_MIRRORED_REPEAT = 1;
    internal const uint VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE = 2;
    internal const uint VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER = 3;
    internal const uint VK_SAMPLER_ADDRESS_MODE_MIRROR_CLAMP_TO_EDGE = 4;
    internal const uint VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK = 0;

    // VkAttachmentLoadOp / VkAttachmentStoreOp / VkSubpassContents / Dynamic Rendering
    internal const uint VK_ATTACHMENT_LOAD_OP_LOAD = 0;
    internal const uint VK_ATTACHMENT_LOAD_OP_CLEAR = 1;
    internal const uint VK_ATTACHMENT_LOAD_OP_DONT_CARE = 2;
    internal const uint VK_ATTACHMENT_STORE_OP_STORE = 0;
    internal const uint VK_ATTACHMENT_STORE_OP_DONT_CARE = 1;
    internal const uint VK_RESOLVE_MODE_NONE = 0;
    internal const uint VK_RENDERING_CONTENTS_SECONDARY_COMMAND_BUFFERS_BIT = 0x00000001;
    internal const uint VK_SUBPASS_CONTENTS_INLINE = 0;
    internal const uint VK_SUBPASS_CONTENTS_SECONDARY_COMMAND_BUFFERS = 1;

    // VkSemaphoreType / VkSemaphoreWaitFlagBits
    internal const uint VK_SEMAPHORE_TYPE_BINARY = 0;
    internal const uint VK_SEMAPHORE_TYPE_TIMELINE = 1;
    internal const uint VK_SEMAPHORE_WAIT_ANY_BIT = 0x00000001;

    // VkCommandPoolCreateFlagBits / VkCommandBufferLevel / VkCommandBufferUsageFlagBits
    internal const uint VK_COMMAND_POOL_CREATE_TRANSIENT_BIT = 0x00000001;
    internal const uint VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT = 0x00000002;
    internal const uint VK_COMMAND_BUFFER_LEVEL_PRIMARY = 0;
    internal const uint VK_COMMAND_BUFFER_LEVEL_SECONDARY = 1;
    internal const uint VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT = 0x00000001;
    internal const uint VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT = 0x00000002;
    internal const uint VK_COMMAND_BUFFER_USAGE_SIMULTANEOUS_USE_BIT = 0x00000004;

    // VkIndexType
    internal const uint VK_INDEX_TYPE_UINT16 = 0;
    internal const uint VK_INDEX_TYPE_UINT32 = 1;

    // VkPipelineStageFlagBits
    internal const uint VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT = 0x00000001;
    internal const uint VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT = 0x00000002;
    internal const uint VK_PIPELINE_STAGE_VERTEX_INPUT_BIT = 0x00000004;
    internal const uint VK_PIPELINE_STAGE_VERTEX_SHADER_BIT = 0x00000008;
    internal const uint VK_PIPELINE_STAGE_TESSELLATION_CONTROL_SHADER_BIT = 0x00000010;
    internal const uint VK_PIPELINE_STAGE_TESSELLATION_EVALUATION_SHADER_BIT = 0x00000020;
    internal const uint VK_PIPELINE_STAGE_GEOMETRY_SHADER_BIT = 0x00000040;
    internal const uint VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT = 0x00000080;
    internal const uint VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT = 0x00000100;
    internal const uint VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT = 0x00000200;
    internal const uint VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT = 0x00000400;
    internal const uint VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT = 0x00000800;
    internal const uint VK_PIPELINE_STAGE_TRANSFER_BIT = 0x00001000;
    internal const uint VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT = 0x00002000;
    internal const uint VK_PIPELINE_STAGE_HOST_BIT = 0x00004000;
    internal const uint VK_PIPELINE_STAGE_ALL_GRAPHICS_BIT = 0x00008000;
    internal const uint VK_PIPELINE_STAGE_ALL_COMMANDS_BIT = 0x00010000;

    // VkAccessFlagBits
    internal const uint VK_ACCESS_INDIRECT_COMMAND_READ_BIT = 0x00000001;
    internal const uint VK_ACCESS_INDEX_READ_BIT = 0x00000002;
    internal const uint VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT = 0x00000004;
    internal const uint VK_ACCESS_UNIFORM_READ_BIT = 0x00000008;
    internal const uint VK_ACCESS_SHADER_READ_BIT = 0x00000020;
    internal const uint VK_ACCESS_SHADER_WRITE_BIT = 0x00000040;
    internal const uint VK_ACCESS_COLOR_ATTACHMENT_READ_BIT = 0x00000080;
    internal const uint VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT = 0x00000100;
    internal const uint VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT = 0x00000200;
    internal const uint VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT = 0x00000400;
    internal const uint VK_ACCESS_TRANSFER_READ_BIT = 0x00000800;
    internal const uint VK_ACCESS_TRANSFER_WRITE_BIT = 0x00001000;
    internal const uint VK_ACCESS_HOST_READ_BIT = 0x00002000;
    internal const uint VK_ACCESS_HOST_WRITE_BIT = 0x00004000;
    internal const uint VK_ACCESS_MEMORY_READ_BIT = 0x00008000;
    internal const uint VK_ACCESS_MEMORY_WRITE_BIT = 0x00010000;

    // VkPipelineStageFlagBits2
    internal const ulong VK_PIPELINE_STAGE_2_NONE = 0UL;
    internal const ulong VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT = 0x00000001UL;
    internal const ulong VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT = 0x00000002UL;
    internal const ulong VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT = 0x00000004UL;
    internal const ulong VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT = 0x00000008UL;
    internal const ulong VK_PIPELINE_STAGE_2_TESSELLATION_CONTROL_SHADER_BIT = 0x00000010UL;
    internal const ulong VK_PIPELINE_STAGE_2_TESSELLATION_EVALUATION_SHADER_BIT = 0x00000020UL;
    internal const ulong VK_PIPELINE_STAGE_2_GEOMETRY_SHADER_BIT = 0x00000040UL;
    internal const ulong VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT = 0x00000080UL;
    internal const ulong VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT = 0x00000100UL;
    internal const ulong VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT = 0x00000200UL;
    internal const ulong VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT = 0x00000400UL;
    internal const ulong VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT = 0x00000800UL;
    internal const ulong VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT = 0x00001000UL;
    internal const ulong VK_PIPELINE_STAGE_2_TRANSFER_BIT = 0x00001000UL;
    internal const ulong VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT = 0x00002000UL;
    internal const ulong VK_PIPELINE_STAGE_2_HOST_BIT = 0x00004000UL;
    internal const ulong VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT = 0x00008000UL;
    internal const ulong VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT = 0x00010000UL;
    internal const ulong VK_PIPELINE_STAGE_2_COPY_BIT = 0x100000000UL;
    internal const ulong VK_PIPELINE_STAGE_2_RESOLVE_BIT = 0x200000000UL;
    internal const ulong VK_PIPELINE_STAGE_2_BLIT_BIT = 0x400000000UL;
    internal const ulong VK_PIPELINE_STAGE_2_CLEAR_BIT = 0x800000000UL;
    internal const ulong VK_PIPELINE_STAGE_2_INDEX_INPUT_BIT = 0x1000000000UL;
    internal const ulong VK_PIPELINE_STAGE_2_VERTEX_ATTRIBUTE_INPUT_BIT = 0x2000000000UL;
    internal const ulong VK_PIPELINE_STAGE_2_PRE_RASTERIZATION_SHADERS_BIT = 0x4000000000UL;

    // VkAccessFlagBits2
    internal const ulong VK_ACCESS_2_NONE = 0UL;
    internal const ulong VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT = 0x00000001UL;
    internal const ulong VK_ACCESS_2_INDEX_READ_BIT = 0x00000002UL;
    internal const ulong VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT = 0x00000004UL;
    internal const ulong VK_ACCESS_2_UNIFORM_READ_BIT = 0x00000008UL;
    internal const ulong VK_ACCESS_2_INPUT_ATTACHMENT_READ_BIT = 0x00000010UL;
    internal const ulong VK_ACCESS_2_SHADER_READ_BIT = 0x00000020UL;
    internal const ulong VK_ACCESS_2_SHADER_WRITE_BIT = 0x00000040UL;
    internal const ulong VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT = 0x00000080UL;
    internal const ulong VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT = 0x00000100UL;
    internal const ulong VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT = 0x00000200UL;
    internal const ulong VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT = 0x00000400UL;
    internal const ulong VK_ACCESS_2_TRANSFER_READ_BIT = 0x00000800UL;
    internal const ulong VK_ACCESS_2_TRANSFER_WRITE_BIT = 0x00001000UL;
    internal const ulong VK_ACCESS_2_HOST_READ_BIT = 0x00002000UL;
    internal const ulong VK_ACCESS_2_HOST_WRITE_BIT = 0x00004000UL;
    internal const ulong VK_ACCESS_2_MEMORY_READ_BIT = 0x00008000UL;
    internal const ulong VK_ACCESS_2_MEMORY_WRITE_BIT = 0x00010000UL;
    internal const ulong VK_ACCESS_2_SHADER_SAMPLED_READ_BIT = 0x100000000UL;
    internal const ulong VK_ACCESS_2_SHADER_STORAGE_READ_BIT = 0x200000000UL;
    internal const ulong VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT = 0x400000000UL;

    // -------------------------------------------------------------------------
    // Dynamic library loader
    // -------------------------------------------------------------------------

    private static readonly object LoaderLock = new();
    private static nint _loaderHandle;
    private static delegate* unmanaged<nint, byte*, nint> _vkGetInstanceProcAddr;

    internal static bool TryLoadLoader(out delegate* unmanaged<nint, byte*, nint> getInstanceProcAddr, out string? error)
    {
        lock (LoaderLock)
        {
            if (_vkGetInstanceProcAddr != null)
            {
                getInstanceProcAddr = _vkGetInstanceProcAddr;
                error = null;
                return true;
            }

            string[] candidates = OperatingSystem.IsWindows()
                ? ["vulkan-1.dll"]
                : OperatingSystem.IsMacOS()
                    ? ["libvulkan.1.dylib", "libvulkan.dylib", "libMoltenVK.dylib"]
                    : ["libvulkan.so.1", "libvulkan.so"];

            foreach (string candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, out nint handle))
                {
                    if (NativeLibrary.TryGetExport(handle, "vkGetInstanceProcAddr", out nint proc))
                    {
                        _loaderHandle = handle;
                        _vkGetInstanceProcAddr = (delegate* unmanaged<nint, byte*, nint>)proc;
                        getInstanceProcAddr = _vkGetInstanceProcAddr;
                        error = null;
                        return true;
                    }
                    NativeLibrary.Free(handle);
                }
            }

            getInstanceProcAddr = null;
            error = $"Could not load Vulkan loader ({string.Join(", ", candidates)}).";
            return false;
        }
    }

    internal static nint GetInstanceProc(delegate* unmanaged<nint, byte*, nint> getInstanceProcAddr, nint instance, string name)
    {
        int byteCount = Encoding.ASCII.GetByteCount(name);
        Span<byte> buf = byteCount < 128 ? stackalloc byte[byteCount + 1] : new byte[byteCount + 1];
        Encoding.ASCII.GetBytes(name, buf);
        buf[byteCount] = 0;
        fixed (byte* ptr = buf)
        {
            return getInstanceProcAddr(instance, ptr);
        }
    }

    internal static nint GetDeviceProc(delegate* unmanaged<nint, byte*, nint> getDeviceProcAddr, nint device, string name)
    {
        int byteCount = Encoding.ASCII.GetByteCount(name);
        Span<byte> buf = byteCount < 128 ? stackalloc byte[byteCount + 1] : new byte[byteCount + 1];
        Encoding.ASCII.GetBytes(name, buf);
        buf[byteCount] = 0;
        fixed (byte* ptr = buf)
        {
            return getDeviceProcAddr(device, ptr);
        }
    }

    internal static void CheckResult(int result, string operation)
    {
        if (result != VK_SUCCESS)
        {
            if (result is VK_ERROR_OUT_OF_HOST_MEMORY or VK_ERROR_OUT_OF_DEVICE_MEMORY or VK_ERROR_DEVICE_LOST
                or VK_ERROR_OUT_OF_POOL_MEMORY or VK_ERROR_FRAGMENTED_POOL)
                VulkanMemoryAllocator.CheckMemoryResult(result, operation);
            throw new InvalidOperationException($"Vulkan call '{operation}' failed with VkResult={FormatResult(result)} ({result}).");
        }
    }

    internal static string FormatResult(int result) => result switch
    {
        VK_SUCCESS => "VK_SUCCESS",
        VK_NOT_READY => "VK_NOT_READY",
        VK_TIMEOUT => "VK_TIMEOUT",
        VK_INCOMPLETE => "VK_INCOMPLETE",
        VK_ERROR_OUT_OF_HOST_MEMORY => "VK_ERROR_OUT_OF_HOST_MEMORY",
        VK_ERROR_OUT_OF_DEVICE_MEMORY => "VK_ERROR_OUT_OF_DEVICE_MEMORY",
        VK_ERROR_INITIALIZATION_FAILED => "VK_ERROR_INITIALIZATION_FAILED",
        VK_ERROR_DEVICE_LOST => "VK_ERROR_DEVICE_LOST",
        VK_ERROR_MEMORY_MAP_FAILED => "VK_ERROR_MEMORY_MAP_FAILED",
        VK_ERROR_LAYER_NOT_PRESENT => "VK_ERROR_LAYER_NOT_PRESENT",
        VK_ERROR_EXTENSION_NOT_PRESENT => "VK_ERROR_EXTENSION_NOT_PRESENT",
        VK_ERROR_FEATURE_NOT_PRESENT => "VK_ERROR_FEATURE_NOT_PRESENT",
        VK_ERROR_INCOMPATIBLE_DRIVER => "VK_ERROR_INCOMPATIBLE_DRIVER",
        VK_ERROR_FORMAT_NOT_SUPPORTED => "VK_ERROR_FORMAT_NOT_SUPPORTED",
        VK_ERROR_FRAGMENTED_POOL => "VK_ERROR_FRAGMENTED_POOL",
        VK_ERROR_OUT_OF_POOL_MEMORY => "VK_ERROR_OUT_OF_POOL_MEMORY",
        VK_PIPELINE_COMPILE_REQUIRED => "VK_PIPELINE_COMPILE_REQUIRED",
        _ => $"VK_RESULT_{result}"
    };

    // -------------------------------------------------------------------------
    // Per-instance and per-device dispatch tables
    // -------------------------------------------------------------------------

    internal sealed class InstanceDispatch
    {
        internal readonly delegate* unmanaged<nint, byte*, nint> GetInstanceProcAddr;
        internal readonly delegate* unmanaged<nint, void*, void> DestroyInstance;
        internal readonly delegate* unmanaged<nint, uint*, nint*, int> EnumeratePhysicalDevices;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceProperties*, void> GetPhysicalDeviceProperties;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceProperties2*, void> GetPhysicalDeviceProperties2;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceFeatures2*, void> GetPhysicalDeviceFeatures2;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceFeatures*, void> GetPhysicalDeviceFeatures;
        internal readonly delegate* unmanaged<nint, uint*, VkQueueFamilyProperties*, void> GetPhysicalDeviceQueueFamilyProperties;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties*, void> GetPhysicalDeviceMemoryProperties;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties2*, void> GetPhysicalDeviceMemoryProperties2;
        internal readonly delegate* unmanaged<nint, uint, VkFormatProperties*, void> GetPhysicalDeviceFormatProperties;
        internal readonly delegate* unmanaged<nint, uint, uint, uint, uint, uint, VkImageFormatProperties*, int> GetPhysicalDeviceImageFormatProperties;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceImageFormatInfo2*, VkImageFormatProperties2*, int> GetPhysicalDeviceImageFormatProperties2;
        internal readonly delegate* unmanaged<nint, VkPhysicalDeviceExternalSemaphoreInfo*, VkExternalSemaphoreProperties*, void> GetPhysicalDeviceExternalSemaphoreProperties;
        internal readonly delegate* unmanaged<nint, byte*, uint*, VkExtensionProperties*, int> EnumerateDeviceExtensionProperties;
        internal readonly delegate* unmanaged<nint, VkDeviceCreateInfo*, void*, nint*, int> CreateDevice;
        internal readonly delegate* unmanaged<nint, byte*, nint> GetDeviceProcAddr;

        internal InstanceDispatch(delegate* unmanaged<nint, byte*, nint> getInstanceProcAddr, nint instance)
        {
            GetInstanceProcAddr = getInstanceProcAddr;
            nint Load(string name)
            {
                nint p = GetInstanceProc(getInstanceProcAddr, instance, name);
                if (p == 0)
                {
                    throw new InvalidOperationException($"Vulkan instance entry point '{name}' could not be resolved.");
                }
                return p;
            }

            DestroyInstance = (delegate* unmanaged<nint, void*, void>)Load("vkDestroyInstance");
            EnumeratePhysicalDevices = (delegate* unmanaged<nint, uint*, nint*, int>)Load("vkEnumeratePhysicalDevices");
            GetPhysicalDeviceProperties = (delegate* unmanaged<nint, VkPhysicalDeviceProperties*, void>)Load("vkGetPhysicalDeviceProperties");
            nint props2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceProperties2");
            if (props2 == 0) props2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceProperties2KHR");
            GetPhysicalDeviceProperties2 = (delegate* unmanaged<nint, VkPhysicalDeviceProperties2*, void>)props2;
            nint feats2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceFeatures2");
            if (feats2 == 0) feats2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceFeatures2KHR");
            GetPhysicalDeviceFeatures2 = (delegate* unmanaged<nint, VkPhysicalDeviceFeatures2*, void>)feats2;
            GetPhysicalDeviceFeatures = (delegate* unmanaged<nint, VkPhysicalDeviceFeatures*, void>)Load("vkGetPhysicalDeviceFeatures");
            GetPhysicalDeviceQueueFamilyProperties = (delegate* unmanaged<nint, uint*, VkQueueFamilyProperties*, void>)Load("vkGetPhysicalDeviceQueueFamilyProperties");
            GetPhysicalDeviceMemoryProperties = (delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties*, void>)Load("vkGetPhysicalDeviceMemoryProperties");
            nint memProps2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceMemoryProperties2");
            if (memProps2 == 0) memProps2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceMemoryProperties2KHR");
            GetPhysicalDeviceMemoryProperties2 = (delegate* unmanaged<nint, VkPhysicalDeviceMemoryProperties2*, void>)memProps2;
            GetPhysicalDeviceFormatProperties = (delegate* unmanaged<nint, uint, VkFormatProperties*, void>)Load("vkGetPhysicalDeviceFormatProperties");
            GetPhysicalDeviceImageFormatProperties = (delegate* unmanaged<nint, uint, uint, uint, uint, uint, VkImageFormatProperties*, int>)Load("vkGetPhysicalDeviceImageFormatProperties");
            nint imgFmtProps2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceImageFormatProperties2");
            if (imgFmtProps2 == 0) imgFmtProps2 = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceImageFormatProperties2KHR");
            GetPhysicalDeviceImageFormatProperties2 = (delegate* unmanaged<nint, VkPhysicalDeviceImageFormatInfo2*, VkImageFormatProperties2*, int>)imgFmtProps2;
            nint extSemProps = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceExternalSemaphoreProperties");
            if (extSemProps == 0) extSemProps = GetInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceExternalSemaphorePropertiesKHR");
            GetPhysicalDeviceExternalSemaphoreProperties = (delegate* unmanaged<nint, VkPhysicalDeviceExternalSemaphoreInfo*, VkExternalSemaphoreProperties*, void>)extSemProps;
            EnumerateDeviceExtensionProperties = (delegate* unmanaged<nint, byte*, uint*, VkExtensionProperties*, int>)Load("vkEnumerateDeviceExtensionProperties");
            CreateDevice = (delegate* unmanaged<nint, VkDeviceCreateInfo*, void*, nint*, int>)Load("vkCreateDevice");
            GetDeviceProcAddr = (delegate* unmanaged<nint, byte*, nint>)Load("vkGetDeviceProcAddr");
        }
    }

    internal sealed class DeviceDispatch
    {
        // Lifecycle & Queue
        internal readonly delegate* unmanaged<nint, void*, void> DestroyDevice;
        internal readonly delegate* unmanaged<nint, uint, uint, nint*, void> GetDeviceQueue;
        internal readonly delegate* unmanaged<nint, uint, VkSubmitInfo*, ulong, int> QueueSubmit;
        internal readonly delegate* unmanaged<nint, uint, VkSubmitInfo2*, ulong, int> QueueSubmit2;
        internal readonly delegate* unmanaged<nint, int> QueueWaitIdle;
        internal readonly delegate* unmanaged<nint, int> DeviceWaitIdle;

        // Memory
        internal readonly delegate* unmanaged<nint, VkMemoryAllocateInfo*, void*, ulong*, int> AllocateMemory;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> FreeMemory;
        internal readonly delegate* unmanaged<nint, ulong, ulong, ulong, uint, void**, int> MapMemory;
        internal readonly delegate* unmanaged<nint, ulong, void> UnmapMemory;
        internal readonly delegate* unmanaged<nint, uint, VkMappedMemoryRange*, int> FlushMappedMemoryRanges;
        internal readonly delegate* unmanaged<nint, uint, VkMappedMemoryRange*, int> InvalidateMappedMemoryRanges;
        internal readonly delegate* unmanaged<nint, ulong, float, void> SetDeviceMemoryPriorityEXT;

        // Buffers
        internal readonly delegate* unmanaged<nint, VkBufferCreateInfo*, void*, ulong*, int> CreateBuffer;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyBuffer;
        internal readonly delegate* unmanaged<nint, VkBufferViewCreateInfo*, void*, ulong*, int> CreateBufferView;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyBufferView;
        internal readonly delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void> GetBufferMemoryRequirements;
        internal readonly delegate* unmanaged<nint, VkBufferMemoryRequirementsInfo2*, VkMemoryRequirements2*, void> GetBufferMemoryRequirements2;
        internal readonly delegate* unmanaged<nint, ulong, ulong, ulong, int> BindBufferMemory;
        internal readonly delegate* unmanaged<nint, VkBufferDeviceAddressInfo*, ulong> GetBufferDeviceAddress;

        // Images, Views & Samplers
        internal readonly delegate* unmanaged<nint, VkImageCreateInfo*, void*, ulong*, int> CreateImage;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyImage;
        internal readonly delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void> GetImageMemoryRequirements;
        internal readonly delegate* unmanaged<nint, VkImageMemoryRequirementsInfo2*, VkMemoryRequirements2*, void> GetImageMemoryRequirements2;
        internal readonly delegate* unmanaged<nint, ulong, VkImageSubresource*, VkSubresourceLayout*, void> GetImageSubresourceLayout;
        internal readonly delegate* unmanaged<nint, ulong, ulong, ulong, int> BindImageMemory;
        internal readonly delegate* unmanaged<nint, VkMemoryGetFdInfoKHR*, int*, int> GetMemoryFdKHR;
        internal readonly delegate* unmanaged<nint, VkMemoryGetWin32HandleInfoKHR*, nint*, int> GetMemoryWin32HandleKHR;
        internal readonly delegate* unmanaged<nint, VkSemaphoreGetFdInfoKHR*, int*, int> GetSemaphoreFdKHR;
        internal readonly delegate* unmanaged<nint, VkSemaphoreGetWin32HandleInfoKHR*, nint*, int> GetSemaphoreWin32HandleKHR;
        internal readonly delegate* unmanaged<nint, VkImageViewCreateInfo*, void*, ulong*, int> CreateImageView;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyImageView;
        internal readonly delegate* unmanaged<nint, VkSamplerCreateInfo*, void*, ulong*, int> CreateSampler;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroySampler;

        // Shaders, Descriptors, Pipelines, RenderPasses & Framebuffers
        internal readonly delegate* unmanaged<nint, VkShaderModuleCreateInfo*, void*, ulong*, int> CreateShaderModule;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyShaderModule;
        internal readonly delegate* unmanaged<nint, VkDescriptorSetLayoutCreateInfo*, void*, ulong*, int> CreateDescriptorSetLayout;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyDescriptorSetLayout;
        internal readonly delegate* unmanaged<nint, VkPipelineLayoutCreateInfo*, void*, ulong*, int> CreatePipelineLayout;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyPipelineLayout;
        internal readonly delegate* unmanaged<nint, VkDescriptorPoolCreateInfo*, void*, ulong*, int> CreateDescriptorPool;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyDescriptorPool;
        internal readonly delegate* unmanaged<nint, ulong, uint, int> ResetDescriptorPool;
        internal readonly delegate* unmanaged<nint, VkDescriptorSetAllocateInfo*, ulong*, int> AllocateDescriptorSets;
        internal readonly delegate* unmanaged<nint, ulong, uint, ulong*, int> FreeDescriptorSets;
        internal readonly delegate* unmanaged<nint, uint, VkWriteDescriptorSet*, uint, void*, void> UpdateDescriptorSets;
        internal readonly delegate* unmanaged<nint, VkDescriptorUpdateTemplateCreateInfo*, void*, ulong*, int> CreateDescriptorUpdateTemplate;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyDescriptorUpdateTemplate;
        internal readonly delegate* unmanaged<nint, ulong, ulong, void*, void> UpdateDescriptorSetWithTemplate;
        internal readonly delegate* unmanaged<nint, VkRenderPassCreateInfo*, void*, ulong*, int> CreateRenderPass;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyRenderPass;
        internal readonly delegate* unmanaged<nint, VkFramebufferCreateInfo*, void*, ulong*, int> CreateFramebuffer;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyFramebuffer;
        internal readonly delegate* unmanaged<nint, ulong, uint, VkGraphicsPipelineCreateInfo*, void*, ulong*, int> CreateGraphicsPipelines;
        internal readonly delegate* unmanaged<nint, ulong, uint, VkComputePipelineCreateInfo*, void*, ulong*, int> CreateComputePipelines;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyPipeline;
        internal readonly delegate* unmanaged<nint, VkPipelineCacheCreateInfo*, void*, ulong*, int> CreatePipelineCache;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyPipelineCache;
        internal readonly delegate* unmanaged<nint, ulong, nuint*, void*, int> GetPipelineCacheData;

        // Command Pools, Command Buffers & Fences
        internal readonly delegate* unmanaged<nint, VkCommandPoolCreateInfo*, void*, ulong*, int> CreateCommandPool;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyCommandPool;
        internal readonly delegate* unmanaged<nint, ulong, uint, int> ResetCommandPool;
        internal readonly delegate* unmanaged<nint, VkCommandBufferAllocateInfo*, nint*, int> AllocateCommandBuffers;
        internal readonly delegate* unmanaged<nint, ulong, uint, nint*, void> FreeCommandBuffers;
        internal readonly delegate* unmanaged<nint, VkCommandBufferBeginInfo*, int> BeginCommandBuffer;
        internal readonly delegate* unmanaged<nint, int> EndCommandBuffer;
        internal readonly delegate* unmanaged<nint, uint, int> ResetCommandBuffer;
        internal readonly delegate* unmanaged<nint, VkSemaphoreCreateInfo*, void*, ulong*, int> CreateSemaphore;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroySemaphore;
        internal readonly delegate* unmanaged<nint, ulong, ulong*, int> GetSemaphoreCounterValue;
        internal readonly delegate* unmanaged<nint, VkSemaphoreWaitInfo*, ulong, int> WaitSemaphores;
        internal readonly delegate* unmanaged<nint, VkSemaphoreSignalInfo*, int> SignalSemaphore;
        internal readonly delegate* unmanaged<nint, VkFenceCreateInfo*, void*, ulong*, int> CreateFence;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyFence;
        internal readonly delegate* unmanaged<nint, uint, ulong*, uint, ulong, int> WaitForFences;
        internal readonly delegate* unmanaged<nint, uint, ulong*, int> ResetFences;

        // Command Recording
        internal readonly delegate* unmanaged<nint, uint, uint, uint, uint, VkMemoryBarrier*, uint, VkBufferMemoryBarrier*, uint, VkImageMemoryBarrier*, void> CmdPipelineBarrier;
        internal readonly delegate* unmanaged<nint, VkDependencyInfo*, void> CmdPipelineBarrier2;
        internal readonly delegate* unmanaged<nint, ulong, uint, VkClearColorValue*, uint, VkImageSubresourceRange*, void> CmdClearColorImage;
        internal readonly delegate* unmanaged<nint, ulong, uint, VkClearDepthStencilValue*, uint, VkImageSubresourceRange*, void> CmdClearDepthStencilImage;
        internal readonly delegate* unmanaged<nint, uint, VkClearAttachment*, uint, VkClearRect*, void> CmdClearAttachments;
        internal readonly delegate* unmanaged<nint, ulong, ulong, uint, VkBufferCopy*, void> CmdCopyBuffer;
        internal readonly delegate* unmanaged<nint, ulong, ulong, uint, uint, VkBufferImageCopy*, void> CmdCopyBufferToImage;
        internal readonly delegate* unmanaged<nint, ulong, uint, ulong, uint, VkBufferImageCopy*, void> CmdCopyImageToBuffer;
        internal readonly delegate* unmanaged<nint, VkQueryPoolCreateInfo*, void*, ulong*, int> CreateQueryPool;
        internal readonly delegate* unmanaged<nint, ulong, void*, void> DestroyQueryPool;
        internal readonly delegate* unmanaged<nint, ulong, uint, uint, void> ResetQueryPool;
        internal readonly delegate* unmanaged<nint, ulong, uint, uint, void> CmdResetQueryPool;
        internal readonly delegate* unmanaged<nint, uint, ulong, uint, void> CmdWriteTimestamp;
        internal readonly delegate* unmanaged<nint, ulong, ulong, uint, void> CmdWriteTimestamp2;
        internal readonly delegate* unmanaged<nint, ulong, uint, uint, nuint, void*, ulong, uint, int> GetQueryPoolResults;
        internal readonly delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, VkImageCopy*, void> CmdCopyImage;
        internal readonly delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, VkImageBlit*, uint, void> CmdBlitImage;
        internal readonly delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, VkImageResolve*, void> CmdResolveImage;
        internal readonly delegate* unmanaged<nint, ulong, ulong, ulong, uint, void> CmdFillBuffer;
        internal readonly delegate* unmanaged<nint, ulong, ulong, ulong, void*, void> CmdUpdateBuffer;
        internal readonly delegate* unmanaged<nint, VkRenderPassBeginInfo*, uint, void> CmdBeginRenderPass;
        internal readonly delegate* unmanaged<nint, void> CmdEndRenderPass;
        internal readonly delegate* unmanaged<nint, VkRenderingInfo*, void> CmdBeginRendering;
        internal readonly delegate* unmanaged<nint, void> CmdEndRendering;
        internal readonly delegate* unmanaged<nint, uint, ulong, void> CmdBindPipeline;
        internal readonly delegate* unmanaged<nint, uint, uint, VkViewport*, void> CmdSetViewport;
        internal readonly delegate* unmanaged<nint, uint, uint, VkRect2D*, void> CmdSetScissor;
        internal readonly delegate* unmanaged<nint, uint, uint, void> CmdSetStencilReference;
        internal readonly delegate* unmanaged<nint, float, float, float, void> CmdSetDepthBias;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetCullMode;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetFrontFace;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetPrimitiveTopology;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetDepthTestEnable;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetDepthWriteEnable;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetDepthCompareOp;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetStencilTestEnable;
        internal readonly delegate* unmanaged<nint, uint, uint, uint, uint, uint, void> CmdSetStencilOp;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetDepthBiasEnable;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetPrimitiveRestartEnable;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetRasterizerDiscardEnable;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetPolygonModeEXT;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetDepthClampEnableEXT;
        internal readonly delegate* unmanaged<nint, uint, uint, uint*, void> CmdSetColorBlendEnableEXT;
        internal readonly delegate* unmanaged<nint, uint, uint, VkColorBlendEquationEXT*, void> CmdSetColorBlendEquationEXT;
        internal readonly delegate* unmanaged<nint, uint, uint, uint*, void> CmdSetColorWriteMaskEXT;
        internal readonly delegate* unmanaged<nint, uint, void> CmdSetAlphaToCoverageEnableEXT;
        internal readonly delegate* unmanaged<nint, ulong, uint, uint, uint, void*, void> CmdPushConstants;
        internal readonly delegate* unmanaged<nint, uint, ulong, uint, uint, VkWriteDescriptorSet*, void> CmdPushDescriptorSet;
        internal readonly delegate* unmanaged<nint, uint, ulong, uint, uint, ulong*, uint, uint*, void> CmdBindDescriptorSets;
        internal readonly delegate* unmanaged<nint, uint, uint, ulong*, ulong*, void> CmdBindVertexBuffers;
        internal readonly delegate* unmanaged<nint, ulong, ulong, uint, void> CmdBindIndexBuffer;
        internal readonly delegate* unmanaged<nint, uint, uint, uint, uint, void> CmdDraw;
        internal readonly delegate* unmanaged<nint, ulong, ulong, ulong, ulong, uint, uint, void> CmdDrawIndexedIndirectCount;
        internal readonly delegate* unmanaged<nint, uint, nint*, void> CmdExecuteCommands;
        internal readonly delegate* unmanaged<nint, ulong, ulong, uint, uint, void> CmdDrawIndexedIndirect;
        internal readonly delegate* unmanaged<nint, uint, uint, uint, int, uint, void> CmdDrawIndexed;
        internal readonly delegate* unmanaged<nint, uint, uint, uint, void> CmdDispatch;

        internal DeviceDispatch(delegate* unmanaged<nint, byte*, nint> getDeviceProcAddr, nint device)
        {
            nint Load(string name)
            {
                nint p = GetDeviceProc(getDeviceProcAddr, device, name);
                if (p == 0)
                {
                    throw new InvalidOperationException($"Vulkan device entry point '{name}' could not be resolved.");
                }
                return p;
            }

            nint LoadOptional(string coreName, string? extName = null)
            {
                nint p = GetDeviceProc(getDeviceProcAddr, device, coreName);
                if (p == 0 && extName != null)
                {
                    p = GetDeviceProc(getDeviceProcAddr, device, extName);
                }
                return p;
            }

            DestroyDevice = (delegate* unmanaged<nint, void*, void>)Load("vkDestroyDevice");
            GetDeviceQueue = (delegate* unmanaged<nint, uint, uint, nint*, void>)Load("vkGetDeviceQueue");
            QueueSubmit = (delegate* unmanaged<nint, uint, VkSubmitInfo*, ulong, int>)Load("vkQueueSubmit");
            QueueSubmit2 = (delegate* unmanaged<nint, uint, VkSubmitInfo2*, ulong, int>)LoadOptional("vkQueueSubmit2", "vkQueueSubmit2KHR");
            QueueWaitIdle = (delegate* unmanaged<nint, int>)Load("vkQueueWaitIdle");
            DeviceWaitIdle = (delegate* unmanaged<nint, int>)Load("vkDeviceWaitIdle");

            AllocateMemory = (delegate* unmanaged<nint, VkMemoryAllocateInfo*, void*, ulong*, int>)Load("vkAllocateMemory");
            FreeMemory = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkFreeMemory");
            MapMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, uint, void**, int>)Load("vkMapMemory");
            UnmapMemory = (delegate* unmanaged<nint, ulong, void>)Load("vkUnmapMemory");
            FlushMappedMemoryRanges = (delegate* unmanaged<nint, uint, VkMappedMemoryRange*, int>)Load("vkFlushMappedMemoryRanges");
            InvalidateMappedMemoryRanges = (delegate* unmanaged<nint, uint, VkMappedMemoryRange*, int>)Load("vkInvalidateMappedMemoryRanges");
            SetDeviceMemoryPriorityEXT = (delegate* unmanaged<nint, ulong, float, void>)LoadOptional("vkSetDeviceMemoryPriorityEXT");

            CreateBuffer = (delegate* unmanaged<nint, VkBufferCreateInfo*, void*, ulong*, int>)Load("vkCreateBuffer");
            DestroyBuffer = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyBuffer");
            CreateBufferView = (delegate* unmanaged<nint, VkBufferViewCreateInfo*, void*, ulong*, int>)Load("vkCreateBufferView");
            DestroyBufferView = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyBufferView");
            GetBufferMemoryRequirements = (delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void>)Load("vkGetBufferMemoryRequirements");
            GetBufferMemoryRequirements2 = (delegate* unmanaged<nint, VkBufferMemoryRequirementsInfo2*, VkMemoryRequirements2*, void>)LoadOptional("vkGetBufferMemoryRequirements2", "vkGetBufferMemoryRequirements2KHR");
            BindBufferMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, int>)Load("vkBindBufferMemory");
            GetBufferDeviceAddress = (delegate* unmanaged<nint, VkBufferDeviceAddressInfo*, ulong>)LoadOptional("vkGetBufferDeviceAddress", "vkGetBufferDeviceAddressKHR");

            CreateImage = (delegate* unmanaged<nint, VkImageCreateInfo*, void*, ulong*, int>)Load("vkCreateImage");
            DestroyImage = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyImage");
            GetImageMemoryRequirements = (delegate* unmanaged<nint, ulong, VkMemoryRequirements*, void>)Load("vkGetImageMemoryRequirements");
            nint imgMemReq2 = GetDeviceProc(getDeviceProcAddr, device, "vkGetImageMemoryRequirements2");
            if (imgMemReq2 == 0) imgMemReq2 = GetDeviceProc(getDeviceProcAddr, device, "vkGetImageMemoryRequirements2KHR");
            GetImageMemoryRequirements2 = (delegate* unmanaged<nint, VkImageMemoryRequirementsInfo2*, VkMemoryRequirements2*, void>)imgMemReq2;
            GetImageSubresourceLayout = (delegate* unmanaged<nint, ulong, VkImageSubresource*, VkSubresourceLayout*, void>)Load("vkGetImageSubresourceLayout");
            BindImageMemory = (delegate* unmanaged<nint, ulong, ulong, ulong, int>)Load("vkBindImageMemory");
            GetMemoryFdKHR = (delegate* unmanaged<nint, VkMemoryGetFdInfoKHR*, int*, int>)GetDeviceProc(getDeviceProcAddr, device, "vkGetMemoryFdKHR");
            GetMemoryWin32HandleKHR = (delegate* unmanaged<nint, VkMemoryGetWin32HandleInfoKHR*, nint*, int>)GetDeviceProc(getDeviceProcAddr, device, "vkGetMemoryWin32HandleKHR");
            GetSemaphoreFdKHR = (delegate* unmanaged<nint, VkSemaphoreGetFdInfoKHR*, int*, int>)GetDeviceProc(getDeviceProcAddr, device, "vkGetSemaphoreFdKHR");
            GetSemaphoreWin32HandleKHR = (delegate* unmanaged<nint, VkSemaphoreGetWin32HandleInfoKHR*, nint*, int>)GetDeviceProc(getDeviceProcAddr, device, "vkGetSemaphoreWin32HandleKHR");
            CreateImageView = (delegate* unmanaged<nint, VkImageViewCreateInfo*, void*, ulong*, int>)Load("vkCreateImageView");
            DestroyImageView = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyImageView");
            CreateSampler = (delegate* unmanaged<nint, VkSamplerCreateInfo*, void*, ulong*, int>)Load("vkCreateSampler");
            DestroySampler = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroySampler");

            CreateShaderModule = (delegate* unmanaged<nint, VkShaderModuleCreateInfo*, void*, ulong*, int>)Load("vkCreateShaderModule");
            DestroyShaderModule = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyShaderModule");
            CreateDescriptorSetLayout = (delegate* unmanaged<nint, VkDescriptorSetLayoutCreateInfo*, void*, ulong*, int>)Load("vkCreateDescriptorSetLayout");
            DestroyDescriptorSetLayout = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyDescriptorSetLayout");
            CreatePipelineLayout = (delegate* unmanaged<nint, VkPipelineLayoutCreateInfo*, void*, ulong*, int>)Load("vkCreatePipelineLayout");
            DestroyPipelineLayout = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyPipelineLayout");
            CreateDescriptorPool = (delegate* unmanaged<nint, VkDescriptorPoolCreateInfo*, void*, ulong*, int>)Load("vkCreateDescriptorPool");
            DestroyDescriptorPool = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyDescriptorPool");
            ResetDescriptorPool = (delegate* unmanaged<nint, ulong, uint, int>)Load("vkResetDescriptorPool");
            AllocateDescriptorSets = (delegate* unmanaged<nint, VkDescriptorSetAllocateInfo*, ulong*, int>)Load("vkAllocateDescriptorSets");
            FreeDescriptorSets = (delegate* unmanaged<nint, ulong, uint, ulong*, int>)Load("vkFreeDescriptorSets");
            UpdateDescriptorSets = (delegate* unmanaged<nint, uint, VkWriteDescriptorSet*, uint, void*, void>)Load("vkUpdateDescriptorSets");
            CreateDescriptorUpdateTemplate = (delegate* unmanaged<nint, VkDescriptorUpdateTemplateCreateInfo*, void*, ulong*, int>)LoadOptional("vkCreateDescriptorUpdateTemplate", "vkCreateDescriptorUpdateTemplateKHR");
            DestroyDescriptorUpdateTemplate = (delegate* unmanaged<nint, ulong, void*, void>)LoadOptional("vkDestroyDescriptorUpdateTemplate", "vkDestroyDescriptorUpdateTemplateKHR");
            UpdateDescriptorSetWithTemplate = (delegate* unmanaged<nint, ulong, ulong, void*, void>)LoadOptional("vkUpdateDescriptorSetWithTemplate", "vkUpdateDescriptorSetWithTemplateKHR");
            CreateRenderPass = (delegate* unmanaged<nint, VkRenderPassCreateInfo*, void*, ulong*, int>)Load("vkCreateRenderPass");
            DestroyRenderPass = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyRenderPass");
            CreateFramebuffer = (delegate* unmanaged<nint, VkFramebufferCreateInfo*, void*, ulong*, int>)Load("vkCreateFramebuffer");
            DestroyFramebuffer = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyFramebuffer");
            CreateGraphicsPipelines = (delegate* unmanaged<nint, ulong, uint, VkGraphicsPipelineCreateInfo*, void*, ulong*, int>)Load("vkCreateGraphicsPipelines");
            CreateComputePipelines = (delegate* unmanaged<nint, ulong, uint, VkComputePipelineCreateInfo*, void*, ulong*, int>)Load("vkCreateComputePipelines");
            DestroyPipeline = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyPipeline");
            CreatePipelineCache = (delegate* unmanaged<nint, VkPipelineCacheCreateInfo*, void*, ulong*, int>)Load("vkCreatePipelineCache");
            DestroyPipelineCache = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyPipelineCache");
            GetPipelineCacheData = (delegate* unmanaged<nint, ulong, nuint*, void*, int>)Load("vkGetPipelineCacheData");

            CreateCommandPool = (delegate* unmanaged<nint, VkCommandPoolCreateInfo*, void*, ulong*, int>)Load("vkCreateCommandPool");
            DestroyCommandPool = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyCommandPool");
            ResetCommandPool = (delegate* unmanaged<nint, ulong, uint, int>)Load("vkResetCommandPool");
            AllocateCommandBuffers = (delegate* unmanaged<nint, VkCommandBufferAllocateInfo*, nint*, int>)Load("vkAllocateCommandBuffers");
            FreeCommandBuffers = (delegate* unmanaged<nint, ulong, uint, nint*, void>)Load("vkFreeCommandBuffers");
            BeginCommandBuffer = (delegate* unmanaged<nint, VkCommandBufferBeginInfo*, int>)Load("vkBeginCommandBuffer");
            EndCommandBuffer = (delegate* unmanaged<nint, int>)Load("vkEndCommandBuffer");
            ResetCommandBuffer = (delegate* unmanaged<nint, uint, int>)Load("vkResetCommandBuffer");
            CreateSemaphore = (delegate* unmanaged<nint, VkSemaphoreCreateInfo*, void*, ulong*, int>)Load("vkCreateSemaphore");
            DestroySemaphore = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroySemaphore");
            GetSemaphoreCounterValue = (delegate* unmanaged<nint, ulong, ulong*, int>)LoadOptional("vkGetSemaphoreCounterValue", "vkGetSemaphoreCounterValueKHR");
            WaitSemaphores = (delegate* unmanaged<nint, VkSemaphoreWaitInfo*, ulong, int>)LoadOptional("vkWaitSemaphores", "vkWaitSemaphoresKHR");
            SignalSemaphore = (delegate* unmanaged<nint, VkSemaphoreSignalInfo*, int>)LoadOptional("vkSignalSemaphore", "vkSignalSemaphoreKHR");
            CreateFence = (delegate* unmanaged<nint, VkFenceCreateInfo*, void*, ulong*, int>)Load("vkCreateFence");
            DestroyFence = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyFence");
            WaitForFences = (delegate* unmanaged<nint, uint, ulong*, uint, ulong, int>)Load("vkWaitForFences");
            ResetFences = (delegate* unmanaged<nint, uint, ulong*, int>)Load("vkResetFences");

            CmdPipelineBarrier = (delegate* unmanaged<nint, uint, uint, uint, uint, VkMemoryBarrier*, uint, VkBufferMemoryBarrier*, uint, VkImageMemoryBarrier*, void>)Load("vkCmdPipelineBarrier");
            CmdPipelineBarrier2 = (delegate* unmanaged<nint, VkDependencyInfo*, void>)LoadOptional("vkCmdPipelineBarrier2", "vkCmdPipelineBarrier2KHR");
            CmdClearColorImage = (delegate* unmanaged<nint, ulong, uint, VkClearColorValue*, uint, VkImageSubresourceRange*, void>)Load("vkCmdClearColorImage");
            CmdClearDepthStencilImage = (delegate* unmanaged<nint, ulong, uint, VkClearDepthStencilValue*, uint, VkImageSubresourceRange*, void>)Load("vkCmdClearDepthStencilImage");
            CmdClearAttachments = (delegate* unmanaged<nint, uint, VkClearAttachment*, uint, VkClearRect*, void>)Load("vkCmdClearAttachments");
            CmdCopyBuffer = (delegate* unmanaged<nint, ulong, ulong, uint, VkBufferCopy*, void>)Load("vkCmdCopyBuffer");
            CmdCopyBufferToImage = (delegate* unmanaged<nint, ulong, ulong, uint, uint, VkBufferImageCopy*, void>)Load("vkCmdCopyBufferToImage");
            CmdCopyImageToBuffer = (delegate* unmanaged<nint, ulong, uint, ulong, uint, VkBufferImageCopy*, void>)Load("vkCmdCopyImageToBuffer");
            CreateQueryPool = (delegate* unmanaged<nint, VkQueryPoolCreateInfo*, void*, ulong*, int>)Load("vkCreateQueryPool");
            DestroyQueryPool = (delegate* unmanaged<nint, ulong, void*, void>)Load("vkDestroyQueryPool");
            ResetQueryPool = (delegate* unmanaged<nint, ulong, uint, uint, void>)LoadOptional("vkResetQueryPool", "vkResetQueryPoolEXT");
            CmdResetQueryPool = (delegate* unmanaged<nint, ulong, uint, uint, void>)Load("vkCmdResetQueryPool");
            CmdWriteTimestamp = (delegate* unmanaged<nint, uint, ulong, uint, void>)Load("vkCmdWriteTimestamp");
            CmdWriteTimestamp2 = (delegate* unmanaged<nint, ulong, ulong, uint, void>)LoadOptional("vkCmdWriteTimestamp2", "vkCmdWriteTimestamp2KHR");
            GetQueryPoolResults = (delegate* unmanaged<nint, ulong, uint, uint, nuint, void*, ulong, uint, int>)Load("vkGetQueryPoolResults");
            CmdCopyImage = (delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, VkImageCopy*, void>)Load("vkCmdCopyImage");
            CmdBlitImage = (delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, VkImageBlit*, uint, void>)Load("vkCmdBlitImage");
            CmdResolveImage = (delegate* unmanaged<nint, ulong, uint, ulong, uint, uint, VkImageResolve*, void>)Load("vkCmdResolveImage");
            CmdFillBuffer = (delegate* unmanaged<nint, ulong, ulong, ulong, uint, void>)Load("vkCmdFillBuffer");
            CmdUpdateBuffer = (delegate* unmanaged<nint, ulong, ulong, ulong, void*, void>)Load("vkCmdUpdateBuffer");
            CmdBeginRenderPass = (delegate* unmanaged<nint, VkRenderPassBeginInfo*, uint, void>)Load("vkCmdBeginRenderPass");
            CmdEndRenderPass = (delegate* unmanaged<nint, void>)Load("vkCmdEndRenderPass");
            CmdBeginRendering = (delegate* unmanaged<nint, VkRenderingInfo*, void>)LoadOptional("vkCmdBeginRendering", "vkCmdBeginRenderingKHR");
            CmdEndRendering = (delegate* unmanaged<nint, void>)LoadOptional("vkCmdEndRendering", "vkCmdEndRenderingKHR");
            CmdBindPipeline = (delegate* unmanaged<nint, uint, ulong, void>)Load("vkCmdBindPipeline");
            CmdSetViewport = (delegate* unmanaged<nint, uint, uint, VkViewport*, void>)Load("vkCmdSetViewport");
            CmdSetScissor = (delegate* unmanaged<nint, uint, uint, VkRect2D*, void>)Load("vkCmdSetScissor");
            CmdSetStencilReference = (delegate* unmanaged<nint, uint, uint, void>)Load("vkCmdSetStencilReference");
            CmdSetDepthBias = (delegate* unmanaged<nint, float, float, float, void>)Load("vkCmdSetDepthBias");
            CmdSetCullMode = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetCullMode", "vkCmdSetCullModeEXT");
            CmdSetFrontFace = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetFrontFace", "vkCmdSetFrontFaceEXT");
            CmdSetPrimitiveTopology = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetPrimitiveTopology", "vkCmdSetPrimitiveTopologyEXT");
            CmdSetDepthTestEnable = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetDepthTestEnable", "vkCmdSetDepthTestEnableEXT");
            CmdSetDepthWriteEnable = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetDepthWriteEnable", "vkCmdSetDepthWriteEnableEXT");
            CmdSetDepthCompareOp = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetDepthCompareOp", "vkCmdSetDepthCompareOpEXT");
            CmdSetStencilTestEnable = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetStencilTestEnable", "vkCmdSetStencilTestEnableEXT");
            CmdSetStencilOp = (delegate* unmanaged<nint, uint, uint, uint, uint, uint, void>)LoadOptional("vkCmdSetStencilOp", "vkCmdSetStencilOpEXT");
            CmdSetDepthBiasEnable = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetDepthBiasEnable", "vkCmdSetDepthBiasEnableEXT");
            CmdSetPrimitiveRestartEnable = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetPrimitiveRestartEnable", "vkCmdSetPrimitiveRestartEnableEXT");
            CmdSetRasterizerDiscardEnable = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetRasterizerDiscardEnable", "vkCmdSetRasterizerDiscardEnableEXT");
            CmdSetPolygonModeEXT = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetPolygonModeEXT");
            CmdSetDepthClampEnableEXT = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetDepthClampEnableEXT");
            CmdSetColorBlendEnableEXT = (delegate* unmanaged<nint, uint, uint, uint*, void>)LoadOptional("vkCmdSetColorBlendEnableEXT");
            CmdSetColorBlendEquationEXT = (delegate* unmanaged<nint, uint, uint, VkColorBlendEquationEXT*, void>)LoadOptional("vkCmdSetColorBlendEquationEXT");
            CmdSetColorWriteMaskEXT = (delegate* unmanaged<nint, uint, uint, uint*, void>)LoadOptional("vkCmdSetColorWriteMaskEXT");
            CmdSetAlphaToCoverageEnableEXT = (delegate* unmanaged<nint, uint, void>)LoadOptional("vkCmdSetAlphaToCoverageEnableEXT");
            CmdPushConstants = (delegate* unmanaged<nint, ulong, uint, uint, uint, void*, void>)Load("vkCmdPushConstants");
            CmdPushDescriptorSet = (delegate* unmanaged<nint, uint, ulong, uint, uint, VkWriteDescriptorSet*, void>)LoadOptional("vkCmdPushDescriptorSet", "vkCmdPushDescriptorSetKHR");
            CmdBindDescriptorSets = (delegate* unmanaged<nint, uint, ulong, uint, uint, ulong*, uint, uint*, void>)Load("vkCmdBindDescriptorSets");
            CmdBindVertexBuffers = (delegate* unmanaged<nint, uint, uint, ulong*, ulong*, void>)Load("vkCmdBindVertexBuffers");
            CmdBindIndexBuffer = (delegate* unmanaged<nint, ulong, ulong, uint, void>)Load("vkCmdBindIndexBuffer");
            CmdDraw = (delegate* unmanaged<nint, uint, uint, uint, uint, void>)Load("vkCmdDraw");
            nint drawIndirectCount = GetDeviceProc(getDeviceProcAddr, device, "vkCmdDrawIndexedIndirectCount");
            if (drawIndirectCount == 0) drawIndirectCount = GetDeviceProc(getDeviceProcAddr, device, "vkCmdDrawIndexedIndirectCountKHR");
            CmdDrawIndexedIndirectCount = (delegate* unmanaged<nint, ulong, ulong, ulong, ulong, uint, uint, void>)drawIndirectCount;
            CmdExecuteCommands = (delegate* unmanaged<nint, uint, nint*, void>)Load("vkCmdExecuteCommands");
            CmdDrawIndexedIndirect = (delegate* unmanaged<nint, ulong, ulong, uint, uint, void>)Load("vkCmdDrawIndexedIndirect");
            CmdDrawIndexed = (delegate* unmanaged<nint, uint, uint, uint, int, uint, void>)Load("vkCmdDrawIndexed");
            CmdDispatch = (delegate* unmanaged<nint, uint, uint, uint, void>)Load("vkCmdDispatch");
        }
    }

    // -------------------------------------------------------------------------
    // Vulkan C ABI structures (1.0 / 1.1 / 1.2)
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkApplicationInfo
    {
        public uint SType;
        public void* PNext;
        public byte* PApplicationName;
        public uint ApplicationVersion;
        public byte* PEngineName;
        public uint EngineVersion;
        public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkInstanceCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public VkApplicationInfo* PApplicationInfo;
        public uint EnabledLayerCount;
        public byte** PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public byte** PpEnabledExtensionNames;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExtensionProperties
    {
        public fixed byte ExtensionName[256];
        public uint SpecVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExtent2D
    {
        public uint Width;
        public uint Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExtent3D
    {
        public uint Width;
        public uint Height;
        public uint Depth;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkOffset2D
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkOffset3D
    {
        public int X;
        public int Y;
        public int Z;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkRect2D
    {
        public VkOffset2D Offset;
        public VkExtent2D Extent;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkViewport
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceLimits
    {
        public uint MaxImageDimension1D;
        public uint MaxImageDimension2D;
        public uint MaxImageDimension3D;
        public uint MaxImageDimensionCube;
        public uint MaxImageArrayLayers;
        public uint MaxTexelBufferElements;
        public uint MaxUniformBufferRange;
        public uint MaxStorageBufferRange;
        public uint MaxPushConstantsSize;
        public uint MaxMemoryAllocationCount;
        public uint MaxSamplerAllocationCount;
        public ulong BufferImageGranularity;
        public ulong SparseAddressSpaceSize;
        public uint MaxBoundDescriptorSets;
        public uint MaxPerStageDescriptorSamplers;
        public uint MaxPerStageDescriptorUniformBuffers;
        public uint MaxPerStageDescriptorStorageBuffers;
        public uint MaxPerStageDescriptorSampledImages;
        public uint MaxPerStageDescriptorStorageImages;
        public uint MaxPerStageDescriptorInputAttachments;
        public uint MaxPerStageResources;
        public uint MaxDescriptorSetSamplers;
        public uint MaxDescriptorSetUniformBuffers;
        public uint MaxDescriptorSetUniformBuffersDynamic;
        public uint MaxDescriptorSetStorageBuffers;
        public uint MaxDescriptorSetStorageBuffersDynamic;
        public uint MaxDescriptorSetSampledImages;
        public uint MaxDescriptorSetStorageImages;
        public uint MaxDescriptorSetInputAttachments;
        public uint MaxVertexInputAttributes;
        public uint MaxVertexInputBindings;
        public uint MaxVertexInputAttributeOffset;
        public uint MaxVertexInputBindingStride;
        public uint MaxVertexOutputComponents;
        public uint MaxTessellationGenerationLevel;
        public uint MaxTessellationPatchSize;
        public uint MaxTessellationControlPerVertexInputComponents;
        public uint MaxTessellationControlPerVertexOutputComponents;
        public uint MaxTessellationControlPerPatchOutputComponents;
        public uint MaxTessellationControlTotalOutputComponents;
        public uint MaxTessellationEvaluationInputComponents;
        public uint MaxTessellationEvaluationOutputComponents;
        public uint MaxGeometryShaderInvocations;
        public uint MaxGeometryInputComponents;
        public uint MaxGeometryOutputComponents;
        public uint MaxGeometryOutputVertices;
        public uint MaxGeometryTotalOutputComponents;
        public uint MaxFragmentInputComponents;
        public uint MaxFragmentOutputAttachments;
        public uint MaxFragmentDualSrcAttachments;
        public uint MaxFragmentCombinedOutputResources;
        public uint MaxComputeSharedMemorySize;
        public fixed uint MaxComputeWorkGroupCount[3];
        public uint MaxComputeWorkGroupInvocations;
        public fixed uint MaxComputeWorkGroupSize[3];
        public uint SubPixelPrecisionBits;
        public uint SubTexelPrecisionBits;
        public uint MipmapPrecisionBits;
        public uint MaxDrawIndexedIndexValue;
        public uint MaxDrawIndirectCount;
        public float MaxSamplerLodBias;
        public float MaxSamplerAnisotropy;
        public uint MaxViewports;
        public fixed uint MaxViewportDimensions[2];
        public fixed float ViewportBoundsRange[2];
        public uint ViewportSubPixelBits;
        public nuint MinMemoryMapAlignment;
        public ulong MinTexelBufferOffsetAlignment;
        public ulong MinUniformBufferOffsetAlignment;
        public ulong MinStorageBufferOffsetAlignment;
        public int MinTexelOffset;
        public uint MaxTexelOffset;
        public int MinTexelGatherOffset;
        public uint MaxTexelGatherOffset;
        public float MinInterpolationOffset;
        public float MaxInterpolationOffset;
        public uint SubPixelInterpolationOffsetBits;
        public uint MaxFramebufferWidth;
        public uint MaxFramebufferHeight;
        public uint MaxFramebufferLayers;
        public uint FramebufferColorSampleCounts;
        public uint FramebufferDepthSampleCounts;
        public uint FramebufferStencilSampleCounts;
        public uint FramebufferNoAttachmentsSampleCounts;
        public uint MaxColorAttachments;
        public uint SampledImageColorSampleCounts;
        public uint SampledImageIntegerSampleCounts;
        public uint SampledImageDepthSampleCounts;
        public uint SampledImageStencilSampleCounts;
        public uint StorageImageSampleCounts;
        public uint MaxSampleMaskWords;
        public uint TimestampComputeAndGraphics;
        public float TimestampPeriod;
        public uint MaxClipDistances;
        public uint MaxCullDistances;
        public uint MaxCombinedClipAndCullDistances;
        public uint DiscreteQueuePriorities;
        public fixed float PointSizeRange[2];
        public fixed float LineWidthRange[2];
        public float PointSizeGranularity;
        public float LineWidthGranularity;
        public uint StrictLines;
        public uint StandardSampleLocations;
        public ulong OptimalBufferCopyOffsetAlignment;
        public ulong OptimalBufferCopyRowPitchAlignment;
        public ulong NonCoherentAtomSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceSparseProperties
    {
        public uint ResidencyStandard2DBlockShape;
        public uint ResidencyStandard2DMultisampleBlockShape;
        public uint ResidencyStandard3DBlockShape;
        public uint ResidencyAlignedMipSize;
        public uint ResidencyNonResidentStrict;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceProperties
    {
        public uint ApiVersion;
        public uint DriverVersion;
        public uint VendorID;
        public uint DeviceID;
        public uint DeviceType;
        public fixed byte DeviceName[256];
        public fixed byte PipelineCacheUUID[16];
        public VkPhysicalDeviceLimits Limits;
        public VkPhysicalDeviceSparseProperties SparseProperties;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceProperties2
    {
        public uint SType;
        public void* PNext;
        public VkPhysicalDeviceProperties Properties;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceFeatures2
    {
        public uint SType;
        public void* PNext;
        public VkPhysicalDeviceFeatures Features;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDevicePortabilitySubsetFeaturesKHR
    {
        public uint SType;
        public void* PNext;
        public uint ConstantAlphaColorBlendFactors;
        public uint Events;
        public uint ImageViewFormatReinterpretation;
        public uint ImageViewFormatSwizzle;
        public uint ImageView2DOn3DImage;
        public uint MultisampleArrayImage;
        public uint MutableComparisonSamplers;
        public uint PointPolygons;
        public uint SamplerMipLodBias;
        public uint SeparateStencilMaskRef;
        public uint ShaderSampleRateInterpolationFunctions;
        public uint TessellationIsolines;
        public uint TessellationPointMode;
        public uint TriangleFans;
        public uint VertexAttributeAccessBeyondStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDevicePortabilitySubsetPropertiesKHR
    {
        public uint SType;
        public void* PNext;
        public uint MinVertexInputBindingStrideAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceDescriptorIndexingFeatures
    {
        public uint SType;
        public void* PNext;
        public uint ShaderInputAttachmentArrayDynamicIndexing;
        public uint ShaderUniformTexelBufferArrayDynamicIndexing;
        public uint ShaderStorageTexelBufferArrayDynamicIndexing;
        public uint ShaderUniformBufferArrayNonUniformIndexing;
        public uint ShaderSampledImageArrayNonUniformIndexing;
        public uint ShaderStorageBufferArrayNonUniformIndexing;
        public uint ShaderStorageImageArrayNonUniformIndexing;
        public uint ShaderInputAttachmentArrayNonUniformIndexing;
        public uint ShaderUniformTexelBufferArrayNonUniformIndexing;
        public uint ShaderStorageTexelBufferArrayNonUniformIndexing;
        public uint DescriptorBindingUniformBufferUpdateAfterBind;
        public uint DescriptorBindingSampledImageUpdateAfterBind;
        public uint DescriptorBindingStorageImageUpdateAfterBind;
        public uint DescriptorBindingStorageBufferUpdateAfterBind;
        public uint DescriptorBindingUniformTexelBufferUpdateAfterBind;
        public uint DescriptorBindingStorageTexelBufferUpdateAfterBind;
        public uint DescriptorBindingUpdateUnusedWhilePending;
        public uint DescriptorBindingPartiallyBound;
        public uint DescriptorBindingVariableDescriptorCount;
        public uint RuntimeDescriptorArray;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceDescriptorIndexingProperties
    {
        public uint SType;
        public void* PNext;
        public uint MaxUpdateAfterBindDescriptorsInAllPools;
        public uint ShaderUniformBufferArrayNonUniformIndexingNative;
        public uint ShaderSampledImageArrayNonUniformIndexingNative;
        public uint ShaderStorageBufferArrayNonUniformIndexingNative;
        public uint ShaderStorageImageArrayNonUniformIndexingNative;
        public uint ShaderInputAttachmentArrayNonUniformIndexingNative;
        public uint RobustBufferAccessUpdateAfterBind;
        public uint QuadDivergentImplicitLod;
        public uint MaxPerStageDescriptorUpdateAfterBindSamplers;
        public uint MaxPerStageDescriptorUpdateAfterBindUniformBuffers;
        public uint MaxPerStageDescriptorUpdateAfterBindStorageBuffers;
        public uint MaxPerStageDescriptorUpdateAfterBindSampledImages;
        public uint MaxPerStageDescriptorUpdateAfterBindStorageImages;
        public uint MaxPerStageDescriptorUpdateAfterBindInputAttachments;
        public uint MaxPerStageUpdateAfterBindResources;
        public uint MaxDescriptorSetUpdateAfterBindSamplers;
        public uint MaxDescriptorSetUpdateAfterBindUniformBuffers;
        public uint MaxDescriptorSetUpdateAfterBindUniformBuffersDynamic;
        public uint MaxDescriptorSetUpdateAfterBindStorageBuffers;
        public uint MaxDescriptorSetUpdateAfterBindStorageBuffersDynamic;
        public uint MaxDescriptorSetUpdateAfterBindSampledImages;
        public uint MaxDescriptorSetUpdateAfterBindStorageImages;
        public uint MaxDescriptorSetUpdateAfterBindInputAttachments;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorSetLayoutBindingFlagsCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint BindingCount;
        public uint* PBindingFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorSetVariableDescriptorCountAllocateInfo
    {
        public uint SType;
        public void* PNext;
        public uint DescriptorSetCount;
        public uint* PDescriptorCounts;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceVulkan12Features
    {
        public uint SType;
        public void* PNext;
        public uint SamplerMirrorClampToEdge;
        public uint DrawIndirectCount;
        public uint StorageBuffer8BitAccess;
        public uint UniformAndStorageBuffer8BitAccess;
        public uint StoragePushConstant8;
        public uint ShaderBufferInt64Atomics;
        public uint ShaderSharedInt64Atomics;
        public uint ShaderFloat16;
        public uint ShaderInt8;
        public uint DescriptorIndexing;
        public uint InputAttachmentDynamic;
        public uint UniformTexelDynamic;
        public uint StorageTexelDynamic;
        public uint UniformBufferNonUniform;
        public uint SampledImageNonUniform;
        public uint StorageBufferNonUniform;
        public uint StorageImageNonUniform;
        public uint InputAttachmentNonUniform;
        public uint UniformTexelNonUniform;
        public uint StorageTexelNonUniform;
        public uint UniformBufferUpdate;
        public uint SampledImageUpdate;
        public uint StorageImageUpdate;
        public uint StorageBufferUpdate;
        public uint UniformTexelUpdate;
        public uint StorageTexelUpdate;
        public uint UpdateUnused;
        public uint PartiallyBound;
        public uint VariableCount;
        public uint RuntimeDescriptorArray;
        public uint SamplerFilterMinmax;
        public uint ScalarBlockLayout;
        public uint ImagelessFramebuffer;
        public uint UniformBufferStandardLayout;
        public uint ShaderSubgroupExtendedTypes;
        public uint SeparateDepthStencilLayouts;
        public uint HostQueryReset;
        public uint TimelineSemaphore;
        public uint BufferDeviceAddress;
        public uint BufferDeviceAddressCaptureReplay;
        public uint BufferDeviceAddressMultiDevice;
        public uint VulkanMemoryModel;
        public uint VulkanMemoryModelDeviceScope;
        public uint VulkanMemoryModelAvailabilityVisibilityChains;
        public uint ShaderOutputViewportIndex;
        public uint ShaderOutputLayer;
        public uint SubgroupBroadcastDynamicId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceVulkan13Features
    {
        public uint SType;
        public void* PNext;
        public uint RobustImageAccess;
        public uint InlineUniformBlock;
        public uint DescriptorBindingInlineUniformBlockUpdateAfterBind;
        public uint PipelineCreationCacheControl;
        public uint PrivateData;
        public uint ShaderDemoteToHelperInvocation;
        public uint ShaderTerminateInvocation;
        public uint SubgroupSizeControl;
        public uint ComputeFullSubgroups;
        public uint Synchronization2;
        public uint TextureCompressionASTC_HDR;
        public uint ShaderZeroInitializeWorkgroupMemory;
        public uint DynamicRendering;
        public uint ShaderIntegerDotProduct;
        public uint Maintenance4;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceVulkan14Features
    {
        public uint SType;
        public void* PNext;
        public uint GlobalPriorityQuery;
        public uint ShaderSubgroupRotate;
        public uint ShaderSubgroupRotateClustered;
        public uint ShaderFloatControls2;
        public uint ShaderExpectAssume;
        public uint RectangularLines;
        public uint BresenhamLines;
        public uint SmoothLines;
        public uint StippledRectangularLines;
        public uint StippledBresenhamLines;
        public uint StippledSmoothLines;
        public uint VertexAttributeInstanceRateDivisor;
        public uint VertexAttributeInstanceRateZeroDivisor;
        public uint IndexTypeUint8;
        public uint DynamicRenderingLocalRead;
        public uint Maintenance5;
        public uint Maintenance6;
        public uint PipelineProtectedAccess;
        public uint PipelineRobustness;
        public uint HostImageCopy;
        public uint PushDescriptor;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDevicePushDescriptorProperties
    {
        public uint SType;
        public void* PNext;
        public uint MaxPushDescriptors;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceDynamicRenderingFeatures
    {
        public uint SType;
        public void* PNext;
        public uint DynamicRendering;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceSynchronization2Features
    {
        public uint SType;
        public void* PNext;
        public uint Synchronization2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceTimelineSemaphoreFeatures
    {
        public uint SType;
        public void* PNext;
        public uint TimelineSemaphore;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceBufferDeviceAddressFeatures
    {
        public uint SType;
        public void* PNext;
        public uint BufferDeviceAddress;
        public uint BufferDeviceAddressCaptureReplay;
        public uint BufferDeviceAddressMultiDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceScalarBlockLayoutFeatures
    {
        public uint SType;
        public void* PNext;
        public uint ScalarBlockLayout;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceHostQueryResetFeatures
    {
        public uint SType;
        public void* PNext;
        public uint HostQueryReset;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceShaderDemoteToHelperInvocationFeatures
    {
        public uint SType;
        public void* PNext;
        public uint ShaderDemoteToHelperInvocation;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDevicePipelineCreationCacheControlFeatures
    {
        public uint SType;
        public void* PNext;
        public uint PipelineCreationCacheControl;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceExtendedDynamicStateFeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint ExtendedDynamicState;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceExtendedDynamicState2FeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint ExtendedDynamicState2;
        public uint ExtendedDynamicState2LogicOp;
        public uint ExtendedDynamicState2PatchControlPoints;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceExtendedDynamicState3FeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint ExtendedDynamicState3TessellationDomainOrigin;
        public uint ExtendedDynamicState3DepthClampEnable;
        public uint ExtendedDynamicState3PolygonMode;
        public uint ExtendedDynamicState3RasterizationSamples;
        public uint ExtendedDynamicState3SampleMask;
        public uint ExtendedDynamicState3AlphaToCoverageEnable;
        public uint ExtendedDynamicState3AlphaToOneEnable;
        public uint ExtendedDynamicState3LogicOpEnable;
        public uint ExtendedDynamicState3ColorBlendEnable;
        public uint ExtendedDynamicState3ColorBlendEquation;
        public uint ExtendedDynamicState3ColorWriteMask;
        public uint ExtendedDynamicState3RasterizationStream;
        public uint ExtendedDynamicState3ConservativeRasterizationMode;
        public uint ExtendedDynamicState3ExtraPrimitiveOverestimationSize;
        public uint ExtendedDynamicState3DepthClipEnable;
        public uint ExtendedDynamicState3SampleLocationsEnable;
        public uint ExtendedDynamicState3ColorBlendAdvanced;
        public uint ExtendedDynamicState3ProvokingVertexMode;
        public uint ExtendedDynamicState3LineRasterizationMode;
        public uint ExtendedDynamicState3LineStippleEnable;
        public uint ExtendedDynamicState3DepthClipNegativeOneToOne;
        public uint ExtendedDynamicState3ViewportWScalingEnable;
        public uint ExtendedDynamicState3ViewportSwizzle;
        public uint ExtendedDynamicState3CoverageToColorEnable;
        public uint ExtendedDynamicState3CoverageToColorLocation;
        public uint ExtendedDynamicState3CoverageModulationMode;
        public uint ExtendedDynamicState3CoverageModulationTableEnable;
        public uint ExtendedDynamicState3CoverageModulationTable;
        public uint ExtendedDynamicState3CoverageReductionMode;
        public uint ExtendedDynamicState3RepresentativeFragmentTestEnable;
        public uint ExtendedDynamicState3ShadingRateImageEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceRobustness2FeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint RobustBufferAccess2;
        public uint RobustImageAccess2;
        public uint NullDescriptor;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceMemoryPriorityFeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint MemoryPriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryPriorityAllocateInfoEXT
    {
        public uint SType;
        public void* PNext;
        public float Priority;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDevicePageableDeviceLocalMemoryFeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint PageableDeviceLocalMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceCustomBorderColorFeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint CustomBorderColors;
        public uint CustomBorderColorWithoutFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesEXT
    {
        public uint SType;
        public void* PNext;
        public uint DynamicRenderingUnusedAttachments;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryAllocateFlagsInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint DeviceMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferDeviceAddressInfo
    {
        public uint SType;
        public void* PNext;
        public ulong Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferViewCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public ulong Buffer;
        public uint Format;
        public ulong Offset;
        public ulong Range;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPushConstantRange
    {
        public uint StageFlags;
        public uint Offset;
        public uint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorUpdateTemplateEntry
    {
        public uint DstBinding;
        public uint DstArrayElement;
        public uint DescriptorCount;
        public uint DescriptorType;
        public nuint Offset;
        public nuint Stride;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorUpdateTemplateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint DescriptorUpdateEntryCount;
        public VkDescriptorUpdateTemplateEntry* PDescriptorUpdateEntries;
        public uint TemplateType;
        public ulong DescriptorSetLayout;
        public uint PipelineBindPoint;
        public ulong PipelineLayout;
        public uint Set;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkColorBlendEquationEXT
    {
        public uint SrcColorBlendFactor;
        public uint DstColorBlendFactor;
        public uint ColorBlendOp;
        public uint SrcAlphaBlendFactor;
        public uint DstAlphaBlendFactor;
        public uint AlphaBlendOp;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreTypeCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint SemaphoreType;
        public ulong InitialValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreWaitInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint SemaphoreCount;
        public ulong* PSemaphores;
        public ulong* PValues;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreSignalInfo
    {
        public uint SType;
        public void* PNext;
        public ulong Semaphore;
        public ulong Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryBarrier2
    {
        public uint SType;
        public void* PNext;
        public ulong SrcStageMask;
        public ulong SrcAccessMask;
        public ulong DstStageMask;
        public ulong DstAccessMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferMemoryBarrier2
    {
        public uint SType;
        public void* PNext;
        public ulong SrcStageMask;
        public ulong SrcAccessMask;
        public ulong DstStageMask;
        public ulong DstAccessMask;
        public uint SrcQueueFamilyIndex;
        public uint DstQueueFamilyIndex;
        public ulong Buffer;
        public ulong Offset;
        public ulong Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageMemoryBarrier2
    {
        public uint SType;
        public void* PNext;
        public ulong SrcStageMask;
        public ulong SrcAccessMask;
        public ulong DstStageMask;
        public ulong DstAccessMask;
        public uint OldLayout;
        public uint NewLayout;
        public uint SrcQueueFamilyIndex;
        public uint DstQueueFamilyIndex;
        public ulong Image;
        public VkImageSubresourceRange SubresourceRange;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDependencyInfo
    {
        public uint SType;
        public void* PNext;
        public uint DependencyFlags;
        public uint MemoryBarrierCount;
        public VkMemoryBarrier2* PMemoryBarriers;
        public uint BufferMemoryBarrierCount;
        public VkBufferMemoryBarrier2* PBufferMemoryBarriers;
        public uint ImageMemoryBarrierCount;
        public VkImageMemoryBarrier2* PImageMemoryBarriers;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreSubmitInfo
    {
        public uint SType;
        public void* PNext;
        public ulong Semaphore;
        public ulong Value;
        public ulong StageMask;
        public uint DeviceIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandBufferSubmitInfo
    {
        public uint SType;
        public void* PNext;
        public nint CommandBuffer;
        public uint DeviceMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSubmitInfo2
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint WaitSemaphoreInfoCount;
        public VkSemaphoreSubmitInfo* PWaitSemaphoreInfos;
        public uint CommandBufferInfoCount;
        public VkCommandBufferSubmitInfo* PCommandBufferInfos;
        public uint SignalSemaphoreInfoCount;
        public VkSemaphoreSubmitInfo* PSignalSemaphoreInfos;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkRenderingAttachmentInfo
    {
        public uint SType;
        public void* PNext;
        public ulong ImageView;
        public uint ImageLayout;
        public uint ResolveMode;
        public ulong ResolveImageView;
        public uint ResolveImageLayout;
        public uint LoadOp;
        public uint StoreOp;
        public VkClearValue ClearValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkRenderingInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public VkRect2D RenderArea;
        public uint LayerCount;
        public uint ViewMask;
        public uint ColorAttachmentCount;
        public VkRenderingAttachmentInfo* PColorAttachments;
        public VkRenderingAttachmentInfo* PDepthAttachment;
        public VkRenderingAttachmentInfo* PStencilAttachment;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineRenderingCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint ViewMask;
        public uint ColorAttachmentCount;
        public uint* PColorAttachmentFormats;
        public uint DepthAttachmentFormat;
        public uint StencilAttachmentFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceFeatures
    {
        public uint RobustBufferAccess;
        public uint FullDrawIndexUint32;
        public uint ImageCubeArray;
        public uint IndependentBlend;
        public uint GeometryShader;
        public uint TessellationShader;
        public uint SampleRateShading;
        public uint DualSrcBlend;
        public uint LogicOp;
        public uint MultiDrawIndirect;
        public uint DrawIndirectFirstInstance;
        public uint DepthClamp;
        public uint DepthBiasClamp;
        public uint FillModeNonSolid;
        public uint DepthBounds;
        public uint WideLines;
        public uint LargePoints;
        public uint AlphaToOne;
        public uint MultiViewport;
        public uint SamplerAnisotropy;
        public uint TextureCompressionETC2;
        public uint TextureCompressionASTC_LDR;
        public uint TextureCompressionBC;
        public uint OcclusionQueryPrecise;
        public uint PipelineStatisticsQuery;
        public uint VertexPipelineStoresAndAtomics;
        public uint FragmentStoresAndAtomics;
        public uint ShaderTessellationAndGeometryPointSize;
        public uint ShaderImageGatherExtended;
        public uint ShaderStorageImageExtendedFormats;
        public uint ShaderStorageImageMultisample;
        public uint ShaderStorageImageReadWithoutFormat;
        public uint ShaderStorageImageWriteWithoutFormat;
        public uint ShaderUniformBufferArrayDynamicIndexing;
        public uint ShaderSampledImageArrayDynamicIndexing;
        public uint ShaderStorageBufferArrayDynamicIndexing;
        public uint ShaderStorageImageArrayDynamicIndexing;
        public uint ShaderClipDistance;
        public uint ShaderCullDistance;
        public uint ShaderFloat64;
        public uint ShaderInt64;
        public uint ShaderInt16;
        public uint ShaderResourceResidency;
        public uint ShaderResourceMinLod;
        public uint SparseBinding;
        public uint SparseResidencyBuffer;
        public uint SparseResidencyImage2D;
        public uint SparseResidencyImage3D;
        public uint SparseResidency2Samples;
        public uint SparseResidency4Samples;
        public uint SparseResidency8Samples;
        public uint SparseResidency16Samples;
        public uint SparseResidencyAliased;
        public uint VariableMultisampleRate;
        public uint InheritedQueries;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkQueueFamilyProperties
    {
        public uint QueueFlags;
        public uint QueueCount;
        public uint TimestampValidBits;
        public VkExtent3D MinImageTransferGranularity;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryType
    {
        public uint PropertyFlags;
        public uint HeapIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryHeap
    {
        public ulong Size;
        public uint Flags;
    }

    [InlineArray(32)]
    internal struct VkMemoryTypeArray32
    {
        private VkMemoryType _element0;
    }

    [InlineArray(16)]
    internal struct VkMemoryHeapArray16
    {
        private VkMemoryHeap _element0;
    }

    [InlineArray(16)]
    internal struct VkUInt64Array16
    {
        private ulong _element0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceMemoryProperties
    {
        public uint MemoryTypeCount;
        public VkMemoryTypeArray32 MemoryTypes;
        public uint MemoryHeapCount;
        public VkMemoryHeapArray16 MemoryHeaps;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceMemoryProperties2
    {
        public uint SType;
        public void* PNext;
        public VkPhysicalDeviceMemoryProperties MemoryProperties;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceMemoryBudgetPropertiesEXT
    {
        public uint SType;
        public void* PNext;
        public VkUInt64Array16 HeapBudget;
        public VkUInt64Array16 HeapUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkFormatProperties
    {
        public uint LinearTilingFeatures;
        public uint OptimalTilingFeatures;
        public uint BufferFeatures;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageFormatProperties
    {
        public VkExtent3D MaxExtent;
        public uint MaxMipLevels;
        public uint MaxArrayLayers;
        public uint SampleCounts;
        public ulong MaxResourceSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDeviceQueueCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint QueueFamilyIndex;
        public uint QueueCount;
        public float* PQueuePriorities;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDeviceCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint QueueCreateInfoCount;
        public VkDeviceQueueCreateInfo* PQueueCreateInfos;
        public uint EnabledLayerCount;
        public byte** PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public byte** PpEnabledExtensionNames;
        public VkPhysicalDeviceFeatures* PEnabledFeatures;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryRequirements
    {
        public ulong Size;
        public ulong Alignment;
        public uint MemoryTypeBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryAllocateInfo
    {
        public uint SType;
        public void* PNext;
        public ulong AllocationSize;
        public uint MemoryTypeIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMappedMemoryRange
    {
        public uint SType;
        public void* PNext;
        public ulong Memory;
        public ulong Offset;
        public ulong Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public ulong Size;
        public uint Usage;
        public uint SharingMode;
        public uint QueueFamilyIndexCount;
        public uint* PQueueFamilyIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint ImageType;
        public uint Format;
        public VkExtent3D Extent;
        public uint MipLevels;
        public uint ArrayLayers;
        public uint Samples;
        public uint Tiling;
        public uint Usage;
        public uint SharingMode;
        public uint QueueFamilyIndexCount;
        public uint* PQueueFamilyIndices;
        public uint InitialLayout;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkComponentMapping
    {
        public uint R;
        public uint G;
        public uint B;
        public uint A;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageSubresourceRange
    {
        public uint AspectMask;
        public uint BaseMipLevel;
        public uint LevelCount;
        public uint BaseArrayLayer;
        public uint LayerCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageSubresourceLayers
    {
        public uint AspectMask;
        public uint MipLevel;
        public uint BaseArrayLayer;
        public uint LayerCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageViewCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public ulong Image;
        public uint ViewType;
        public uint Format;
        public VkComponentMapping Components;
        public VkImageSubresourceRange SubresourceRange;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSamplerCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint MagFilter;
        public uint MinFilter;
        public uint MipmapMode;
        public uint AddressModeU;
        public uint AddressModeV;
        public uint AddressModeW;
        public float MipLodBias;
        public uint AnisotropyEnable;
        public float MaxAnisotropy;
        public uint CompareEnable;
        public uint CompareOp;
        public float MinLod;
        public float MaxLod;
        public uint BorderColor;
        public uint UnnormalizedCoordinates;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkShaderModuleCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public nuint CodeSize;
        public uint* PCode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineCacheCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public nuint InitialDataSize;
        public void* PInitialData;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorSetLayoutBinding
    {
        public uint Binding;
        public uint DescriptorType;
        public uint DescriptorCount;
        public uint StageFlags;
        public ulong* PImmutableSamplers;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorSetLayoutCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint BindingCount;
        public VkDescriptorSetLayoutBinding* PBindings;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineLayoutCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint SetLayoutCount;
        public ulong* PSetLayouts;
        public uint PushConstantRangeCount;
        public void* PPushConstantRanges;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorPoolSize
    {
        public uint Type;
        public uint DescriptorCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorPoolCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint MaxSets;
        public uint PoolSizeCount;
        public VkDescriptorPoolSize* PPoolSizes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorSetAllocateInfo
    {
        public uint SType;
        public void* PNext;
        public ulong DescriptorPool;
        public uint DescriptorSetCount;
        public ulong* PSetLayouts;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorBufferInfo
    {
        public ulong Buffer;
        public ulong Offset;
        public ulong Range;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDescriptorImageInfo
    {
        public ulong Sampler;
        public ulong ImageView;
        public uint ImageLayout;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkWriteDescriptorSet
    {
        public uint SType;
        public void* PNext;
        public ulong DstSet;
        public uint DstBinding;
        public uint DstArrayElement;
        public uint DescriptorCount;
        public uint DescriptorType;
        public VkDescriptorImageInfo* PImageInfo;
        public VkDescriptorBufferInfo* PBufferInfo;
        public ulong* PTexelBufferView;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCopyDescriptorSet
    {
        public uint SType;
        public void* PNext;
        public ulong SrcSet;
        public uint SrcBinding;
        public uint SrcArrayElement;
        public ulong DstSet;
        public uint DstBinding;
        public uint DstArrayElement;
        public uint DescriptorCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkAttachmentDescription
    {
        public uint Flags;
        public uint Format;
        public uint Samples;
        public uint LoadOp;
        public uint StoreOp;
        public uint StencilLoadOp;
        public uint StencilStoreOp;
        public uint InitialLayout;
        public uint FinalLayout;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkAttachmentReference
    {
        public uint Attachment;
        public uint Layout;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSubpassDescription
    {
        public uint Flags;
        public uint PipelineBindPoint;
        public uint InputAttachmentCount;
        public VkAttachmentReference* PInputAttachments;
        public uint ColorAttachmentCount;
        public VkAttachmentReference* PColorAttachments;
        public VkAttachmentReference* PResolveAttachments;
        public VkAttachmentReference* PDepthStencilAttachment;
        public uint PreserveAttachmentCount;
        public uint* PPreserveAttachments;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSubpassDependency
    {
        public uint SrcSubpass;
        public uint DstSubpass;
        public uint SrcStageMask;
        public uint DstStageMask;
        public uint SrcAccessMask;
        public uint DstAccessMask;
        public uint DependencyFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkRenderPassCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint AttachmentCount;
        public VkAttachmentDescription* PAttachments;
        public uint SubpassCount;
        public VkSubpassDescription* PSubpasses;
        public uint DependencyCount;
        public VkSubpassDependency* PDependencies;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkFramebufferCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public ulong RenderPass;
        public uint AttachmentCount;
        public ulong* PAttachments;
        public uint Width;
        public uint Height;
        public uint Layers;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSpecializationMapEntry
    {
        public uint ConstantID;
        public uint Offset;
        public nuint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSpecializationInfo
    {
        public uint MapEntryCount;
        public VkSpecializationMapEntry* PMapEntries;
        public nuint DataSize;
        public void* PData;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineShaderStageCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint Stage;
        public ulong Module;
        public byte* PName;
        public void* PSpecializationInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkVertexInputBindingDescription
    {
        public uint Binding;
        public uint Stride;
        public uint InputRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkVertexInputAttributeDescription
    {
        public uint Location;
        public uint Binding;
        public uint Format;
        public uint Offset;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineVertexInputStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint VertexBindingDescriptionCount;
        public VkVertexInputBindingDescription* PVertexBindingDescriptions;
        public uint VertexAttributeDescriptionCount;
        public VkVertexInputAttributeDescription* PVertexAttributeDescriptions;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineInputAssemblyStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint Topology;
        public uint PrimitiveRestartEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineTessellationStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint PatchControlPoints;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineViewportStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint ViewportCount;
        public VkViewport* PViewports;
        public uint ScissorCount;
        public VkRect2D* PScissors;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineRasterizationStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint DepthClampEnable;
        public uint RasterizerDiscardEnable;
        public uint PolygonMode;
        public uint CullMode;
        public uint FrontFace;
        public uint DepthBiasEnable;
        public float DepthBiasConstantFactor;
        public float DepthBiasClamp;
        public float DepthBiasSlopeFactor;
        public float LineWidth;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineMultisampleStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint RasterizationSamples;
        public uint SampleShadingEnable;
        public float MinSampleShading;
        public uint* PSampleMask;
        public uint AlphaToCoverageEnable;
        public uint AlphaToOneEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkStencilOpState
    {
        public uint FailOp;
        public uint PassOp;
        public uint DepthFailOp;
        public uint CompareOp;
        public uint CompareMask;
        public uint WriteMask;
        public uint Reference;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineDepthStencilStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint DepthTestEnable;
        public uint DepthWriteEnable;
        public uint DepthCompareOp;
        public uint DepthBoundsTestEnable;
        public uint StencilTestEnable;
        public VkStencilOpState Front;
        public VkStencilOpState Back;
        public float MinDepthBounds;
        public float MaxDepthBounds;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineColorBlendAttachmentState
    {
        public uint BlendEnable;
        public uint SrcColorBlendFactor;
        public uint DstColorBlendFactor;
        public uint ColorBlendOp;
        public uint SrcAlphaBlendFactor;
        public uint DstAlphaBlendFactor;
        public uint AlphaBlendOp;
        public uint ColorWriteMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineColorBlendStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint LogicOpEnable;
        public uint LogicOp;
        public uint AttachmentCount;
        public VkPipelineColorBlendAttachmentState* PAttachments;
        public fixed float BlendConstants[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPipelineDynamicStateCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint DynamicStateCount;
        public uint* PDynamicStates;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkGraphicsPipelineCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint StageCount;
        public VkPipelineShaderStageCreateInfo* PStages;
        public VkPipelineVertexInputStateCreateInfo* PVertexInputState;
        public VkPipelineInputAssemblyStateCreateInfo* PInputAssemblyState;
        public VkPipelineTessellationStateCreateInfo* PTessellationState;
        public VkPipelineViewportStateCreateInfo* PViewportState;
        public VkPipelineRasterizationStateCreateInfo* PRasterizationState;
        public VkPipelineMultisampleStateCreateInfo* PMultisampleState;
        public VkPipelineDepthStencilStateCreateInfo* PDepthStencilState;
        public VkPipelineColorBlendStateCreateInfo* PColorBlendState;
        public VkPipelineDynamicStateCreateInfo* PDynamicState;
        public ulong Layout;
        public ulong RenderPass;
        public uint Subpass;
        public ulong BasePipelineHandle;
        public int BasePipelineIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkComputePipelineCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public VkPipelineShaderStageCreateInfo Stage;
        public ulong Layout;
        public ulong BasePipelineHandle;
        public int BasePipelineIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandPoolCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint QueueFamilyIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandBufferAllocateInfo
    {
        public uint SType;
        public void* PNext;
        public ulong CommandPool;
        public uint Level;
        public uint CommandBufferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandBufferInheritanceInfo
    {
        public uint SType;
        public void* PNext;
        public ulong RenderPass;
        public uint Subpass;
        public ulong Framebuffer;
        public uint OcclusionQueryEnable, QueryFlags, PipelineStatistics;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandBufferBeginInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public void* PInheritanceInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSubmitInfo
    {
        public uint SType;
        public void* PNext;
        public uint WaitSemaphoreCount;
        public ulong* PWaitSemaphores;
        public uint* PWaitDstStageMask;
        public uint CommandBufferCount;
        public nint* PCommandBuffers;
        public uint SignalSemaphoreCount;
        public ulong* PSignalSemaphores;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkFenceCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkQueryPoolCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint Flags;
        public uint QueryType;
        public uint QueryCount;
        public uint PipelineStatistics;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryBarrier
    {
        public uint SType;
        public void* PNext;
        public uint SrcAccessMask;
        public uint DstAccessMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferMemoryBarrier
    {
        public uint SType;
        public void* PNext;
        public uint SrcAccessMask;
        public uint DstAccessMask;
        public uint SrcQueueFamilyIndex;
        public uint DstQueueFamilyIndex;
        public ulong Buffer;
        public ulong Offset;
        public ulong Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageMemoryBarrier
    {
        public uint SType;
        public void* PNext;
        public uint SrcAccessMask;
        public uint DstAccessMask;
        public uint OldLayout;
        public uint NewLayout;
        public uint SrcQueueFamilyIndex;
        public uint DstQueueFamilyIndex;
        public ulong Image;
        public VkImageSubresourceRange SubresourceRange;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferCopy
    {
        public ulong SrcOffset;
        public ulong DstOffset;
        public ulong Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferImageCopy
    {
        public ulong BufferOffset;
        public uint BufferRowLength;
        public uint BufferImageHeight;
        public VkImageSubresourceLayers ImageSubresource;
        public VkOffset3D ImageOffset;
        public VkExtent3D ImageExtent;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageCopy
    {
        public VkImageSubresourceLayers SrcSubresource;
        public VkOffset3D SrcOffset;
        public VkImageSubresourceLayers DstSubresource;
        public VkOffset3D DstOffset;
        public VkExtent3D Extent;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageBlit
    {
        public VkImageSubresourceLayers SrcSubresource;
        public VkOffset3D SrcOffsets0;
        public VkOffset3D SrcOffsets1;
        public VkImageSubresourceLayers DstSubresource;
        public VkOffset3D DstOffsets0;
        public VkOffset3D DstOffsets1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageResolve
    {
        public VkImageSubresourceLayers SrcSubresource;
        public VkOffset3D SrcOffset;
        public VkImageSubresourceLayers DstSubresource;
        public VkOffset3D DstOffset;
        public VkExtent3D Extent;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct VkClearColorValue
    {
        [FieldOffset(0)] public float Float0;
        [FieldOffset(4)] public float Float1;
        [FieldOffset(8)] public float Float2;
        [FieldOffset(12)] public float Float3;
        [FieldOffset(0)] public int Int0;
        [FieldOffset(4)] public int Int1;
        [FieldOffset(8)] public int Int2;
        [FieldOffset(12)] public int Int3;
        [FieldOffset(0)] public uint Uint0;
        [FieldOffset(4)] public uint Uint1;
        [FieldOffset(8)] public uint Uint2;
        [FieldOffset(12)] public uint Uint3;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkClearDepthStencilValue
    {
        public float Depth;
        public uint Stencil;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct VkClearValue
    {
        [FieldOffset(0)] public VkClearColorValue Color;
        [FieldOffset(0)] public VkClearDepthStencilValue DepthStencil;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkClearAttachment
    {
        public uint AspectMask;
        public uint ColorAttachment;
        public VkClearValue ClearValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkClearRect
    {
        public VkRect2D Rect;
        public uint BaseArrayLayer;
        public uint LayerCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkRenderPassBeginInfo
    {
        public uint SType;
        public void* PNext;
        public ulong RenderPass;
        public ulong Framebuffer;
        public VkRect2D RenderArea;
        public uint ClearValueCount;
        public VkClearValue* PClearValues;
    }

    // -------------------------------------------------------------------------
    // External Memory, Dedicated Allocation, External Semaphore & Device ID ABI
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceImageFormatInfo2
    {
        public uint SType;
        public void* PNext;
        public uint Format;
        public uint Type;
        public uint Tiling;
        public uint Usage;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageFormatProperties2
    {
        public uint SType;
        public void* PNext;
        public VkImageFormatProperties ImageFormatProperties;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceExternalImageFormatInfo
    {
        public uint SType;
        public void* PNext;
        public uint HandleType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExternalMemoryProperties
    {
        public uint ExternalMemoryFeatures;
        public uint ExportFromImportedHandleTypes;
        public uint CompatibleHandleTypes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExternalImageFormatProperties
    {
        public uint SType;
        public void* PNext;
        public VkExternalMemoryProperties ExternalMemoryProperties;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceIDProperties
    {
        public uint SType;
        public void* PNext;
        public fixed byte DeviceUUID[16];
        public fixed byte DriverUUID[16];
        public fixed byte DeviceLUID[8];
        public uint DeviceNodeMask;
        public uint DeviceLUIDValid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExternalMemoryImageCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint HandleTypes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExportMemoryAllocateInfo
    {
        public uint SType;
        public void* PNext;
        public uint HandleTypes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryDedicatedRequirements
    {
        public uint SType;
        public void* PNext;
        public uint PrefersDedicatedAllocation;
        public uint RequiresDedicatedAllocation;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryDedicatedAllocateInfo
    {
        public uint SType;
        public void* PNext;
        public ulong Image;
        public ulong Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkBufferMemoryRequirementsInfo2
    {
        public uint SType;
        public void* PNext;
        public ulong Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageMemoryRequirementsInfo2
    {
        public uint SType;
        public void* PNext;
        public ulong Image;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryRequirements2
    {
        public uint SType;
        public void* PNext;
        public VkMemoryRequirements MemoryRequirements;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryGetFdInfoKHR
    {
        public uint SType;
        public void* PNext;
        public ulong Memory;
        public uint HandleType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkMemoryGetWin32HandleInfoKHR
    {
        public uint SType;
        public void* PNext;
        public ulong Memory;
        public uint HandleType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPhysicalDeviceExternalSemaphoreInfo
    {
        public uint SType;
        public void* PNext;
        public uint HandleType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExternalSemaphoreProperties
    {
        public uint SType;
        public void* PNext;
        public uint ExportFromImportedHandleTypes;
        public uint CompatibleHandleTypes;
        public uint ExternalSemaphoreFeatures;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExportSemaphoreCreateInfo
    {
        public uint SType;
        public void* PNext;
        public uint HandleTypes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreGetFdInfoKHR
    {
        public uint SType;
        public void* PNext;
        public ulong Semaphore;
        public uint HandleType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreGetWin32HandleInfoKHR
    {
        public uint SType;
        public void* PNext;
        public ulong Semaphore;
        public uint HandleType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageSubresource
    {
        public uint AspectMask;
        public uint MipLevel;
        public uint ArrayLayer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSubresourceLayout
    {
        public ulong Offset;
        public ulong Size;
        public ulong RowPitch;
        public ulong ArrayPitch;
        public ulong DepthPitch;
    }

    // -------------------------------------------------------------------------
    // Marshaling helpers
    // -------------------------------------------------------------------------

    internal static string ReadFixedUtf8(byte* buffer, int maxBytes)
    {
        int len = 0;
        while (len < maxBytes && buffer[len] != 0)
        {
            len++;
        }
        return Encoding.UTF8.GetString(buffer, len);
    }

    internal static byte* AllocAsciiString(string value, List<nint> allocations)
    {
        int len = Encoding.ASCII.GetByteCount(value);
        nint mem = Marshal.AllocHGlobal(len + 1);
        allocations.Add(mem);
        Span<byte> dst = new((void*)mem, len + 1);
        Encoding.ASCII.GetBytes(value, dst);
        dst[len] = 0;
        return (byte*)mem;
    }
}
