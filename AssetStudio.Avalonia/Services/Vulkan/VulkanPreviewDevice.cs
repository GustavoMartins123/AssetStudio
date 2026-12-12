using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Cross-platform native Vulkan 1.1+ offscreen <see cref="IShaderPreviewDevice"/> implementation
/// with zero-conversion SPIR-V shader execution via <c>vkCreateShaderModule</c>.
/// Supports graphics pipelines (VS/FS + optional GS/Tess), MRT, MSAA resolve, compute dispatch,
/// separate image/sampler and combined image-sampler bindings, all 21 <see cref="PreviewTextureFormat"/>s,
/// and deterministic software Vulkan execution via <c>ASSETSTUDIO_VULKAN_SOFTWARE=1</c>.
/// </summary>
internal sealed unsafe class VulkanPreviewDevice : IShaderPreviewDevice
{
    private const uint SpirVHeaderMagic = 0x07230203u;
    private const int DummyBufferBytes = 65536;

    private readonly VulkanShaderTranslator _translator = new();
    private readonly VulkanContext _context;
    private readonly DeviceDispatch _dev;
    internal string AdapterName => _caps.DeviceName;
    private readonly List<VulkanCommandLane> _recorders = new();
    private VulkanCommandLane? _computeLane;
    private List<(ulong Pool, ulong Set)>? _pendingComputeSets;
    private ulong _readbackBuffer, _readbackMemory;
    private int _readbackCapacity;
    private readonly VkPhysicalDeviceLimits _limits;
    private readonly VulkanContextCapabilities _caps;

    private int _nextHandleId = 1;
    private const int IndirectStride = 5 * sizeof(uint);
    private readonly Dictionary<int, IndirectBuffer> _indirectBuffers = new();
    private sealed record IndirectBuffer(ulong Buffer, ulong Memory, int Capacity)
    {
        public int Written;
    }

    private readonly Dictionary<int, VkBufferResource> _buffers = new();
    private readonly Dictionary<int, VkComputeBufferResource> _computeBuffers = new();
    private readonly Dictionary<int, VkAppendBufferResource> _appendBuffers = new();
    private readonly Dictionary<int, VkTextureResource> _textures = new();
    private readonly Dictionary<int, VkSamplerResource> _samplers = new();
    private readonly Dictionary<int, VkGraphicsPipelineResource> _graphicsPipelines = new();
    private readonly Dictionary<int, VkComputePipelineResource> _computePipelines = new();

    // Cached render passes keyed by attachment format signature
    private readonly Dictionary<RenderPassKey, ulong> _renderPasses = new();

    // Dummy fallback resources for optional/unbound shader descriptors
    private ulong _defaultSampler;
    private ulong _dummyBuffer;
    private ulong _dummyBufferMemory;
    private readonly Dictionary<ShaderPreviewTextureDimension, VkTextureResource> _dummyTextures = new();
    private VkTextureResource? _dummyStorageTexture;

    // Active pass & binding state
    private PreviewRenderPassDesc _activeRenderPass;
    private VkGraphicsPipelineResource? _activeGraphicsPipeline;
    private VkComputePipelineResource? _activeComputePipeline;
    private readonly BoundVertexStream[] _boundVertexStreams = new BoundVertexStream[8];
    private int _boundVertexStreamCount;
    private VkBufferResource? _boundIndexBuffer;
    private int _boundIndexByteOffset;
    private PreviewPrimitiveTopology _activeTopology = PreviewPrimitiveTopology.TriangleList;

    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundConstantBuffer> _boundConstantBuffers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuTextureHandle> _boundTextures = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), GpuSamplerHandle> _boundSamplers = new();
    private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot), BoundStructuredSource> _boundStructuredBuffers = new();
    private readonly Dictionary<int, GpuComputeBufferHandle> _boundComputeOutputBuffers = new();
    private readonly Dictionary<int, GpuTextureHandle> _boundComputeOutputTextures = new();

    private bool _disposed;

    public string BackendName { get; }
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Vulkan;
    public PreviewDeviceCapabilities Capabilities { get; }
    internal VulkanContextCapabilities ContextCapabilities => _caps;

    internal VulkanPreviewDevice() : this(forceSoftware: null)
    {
    }

    internal VulkanPreviewDevice(bool? forceSoftware)
    {
        _context = VulkanContext.Create(forceSoftware);
        _dev = _context.Api;
        _caps = _context.Capabilities;

        VkPhysicalDeviceProperties physProps = default;
        _context.InstanceApi.GetPhysicalDeviceProperties(_context.PhysicalDevice, &physProps);
        _limits = physProps.Limits;
        int uboAlignment = (int)Math.Clamp(physProps.Limits.MinUniformBufferOffsetAlignment, 16UL, 4096UL);

        BackendName = $"Vulkan {_caps.ApiMajor}.{_caps.ApiMinor}";
        Capabilities = new PreviewDeviceCapabilities(
            SupportsCompute: _caps.SupportsCompute,
            SupportsAppendBuffer: _caps.SupportsFragmentStoresAndAtomics,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: _caps.SupportsTextureCompressionBc,
            SupportsRgtc: _caps.SupportsTextureCompressionBc,
            SupportsBptc: _caps.SupportsTextureCompressionBc,
            MaxMsaaSamples: _caps.MaxMsaaSamples,
            IsSoftwareRenderer: _caps.IsSoftwareRenderer,
            SupportsNativeSpirV: true,
            SupportsNativeDxil: false,
            SupportsSeparateSamplers: true,
            MaxColorAttachments: Math.Min(8, _caps.MaxColorAttachments),
            SupportsConstantBufferRange: true,
            ConstantBufferOffsetAlignment: uboAlignment,
            SupportsMapNoOverwriteCb: true,
            SupportsInstancedDrawing: true,
            SupportsIndex16: true,
            SupportsIndexBufferOffset: true,
            SupportsAsyncCompute: _caps.AsyncCompute,
            SupportsParallelRecording: true,
            SupportsIndirectCount: _caps.DrawIndirectCount && physProps.Limits.MaxDrawIndirectCount > 1,
            MaxMultiDrawIndirectCount: _caps.MultiDrawIndirect ? physProps.Limits.MaxDrawIndirectCount : 0,
            MaxBindlessTextures: _caps.BindlessTextures ? (int)Math.Min(1024u,
                Math.Min(physProps.Limits.MaxPerStageResources,
                Math.Min(Math.Min(physProps.Limits.MaxPerStageDescriptorSampledImages, physProps.Limits.MaxDescriptorSetSampledImages),
                         Math.Min(physProps.Limits.MaxPerStageDescriptorSamplers, physProps.Limits.MaxDescriptorSetSamplers)))) : 0);

        try
        {
            using (_context.EnterScope())
            {
                InitializeFallbackResources();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static bool IsAvailable() => VulkanContext.IsAvailable(out _);

    internal static bool IsAvailable(out string? reason, bool? forceSoftware = null) =>
        VulkanContext.IsAvailable(out reason, forceSoftware);

    public IDisposable EnterContextScope() => _context.EnterScope();

    private void InitializeFallbackResources()
    {
        var samplerInfo = new VkSamplerCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
            MagFilter = VK_FILTER_LINEAR,
            MinFilter = VK_FILTER_LINEAR,
            MipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR,
            AddressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
            AddressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
            AddressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
            MaxAnisotropy = 1f,
            CompareOp = VK_COMPARE_OP_ALWAYS,
            MaxLod = VK_LOD_CLAMP_NONE,
            BorderColor = VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK
        };
        ulong sampler = 0;
        CheckResult(_dev.CreateSampler(_context.Device, &samplerInfo, null, &sampler), "vkCreateSampler(Default)");
        _defaultSampler = sampler;

        _context.CreateBuffer(
            DummyBufferBytes,
            VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_VERTEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out _dummyBuffer,
            out _dummyBufferMemory);
        _context.WriteHostMemory(_dummyBufferMemory, new byte[DummyBufferBytes]);

        byte[] whitePixel = [255, 255, 255, 255];
        byte[] cubeWhite = new byte[6 * 4];
        for (int i = 0; i < cubeWhite.Length; i++) cubeWhite[i] = 255;

        _dummyTextures[ShaderPreviewTextureDimension.Texture2D] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            whitePixel,
            default);
        _dummyTextures[ShaderPreviewTextureDimension.Texture2DArray] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture2DArray, ArraySize: 1),
            whitePixel,
            default);
        _dummyTextures[ShaderPreviewTextureDimension.Cube] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube, ArraySize: 6),
            cubeWhite,
            default);
        VkPhysicalDeviceFeatures supportedFeatures = default;
        _context.InstanceApi.GetPhysicalDeviceFeatures(_context.PhysicalDevice, &supportedFeatures);
        if (supportedFeatures.ImageCubeArray != 0)
        {
            Span<PreviewTextureSubresource> cubeSubs =
            [
                new(0, 4, 4, 4), new(4, 4, 4, 4), new(8, 4, 4, 4),
                new(12, 4, 4, 4), new(16, 4, 4, 4), new(20, 4, 4, 4)
            ];
            _dummyTextures[ShaderPreviewTextureDimension.TextureCubeArray] = CreateTextureResourceInternal(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.TextureCubeArray, ArraySize: 6),
                cubeWhite,
                cubeSubs);
        }
        _dummyTextures[ShaderPreviewTextureDimension.Texture3D] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 1),
            whitePixel,
            default);

        _dummyStorageTexture = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess),
            whitePixel,
            default);
    }

    // -------------------------------------------------------------------------
    // Buffers
    // -------------------------------------------------------------------------

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
    {
        if (initialData.Length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialData), "Buffer byte length must be positive.");
        }

        uint usage = MapBufferUsage(kind);
        ulong allocSize = (ulong)initialData.Length;
        _context.CreateBuffer(
            allocSize,
            usage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong buffer,
            out ulong memory);
        _context.WriteHostMemory(memory, initialData);

        int id = _nextHandleId++;
        _buffers.Add(id, new VkBufferResource(buffer, memory, kind, initialData.Length, allocSize, structureStride, mutable, usage));
        return new GpuBufferHandle(id);
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
    {
        WaitForCompute();
        var res = GetBuffer(buffer);
        if (data.Length <= 0)
        {
            return;
        }

        if ((ulong)data.Length <= res.AllocatedSize)
        {
            _context.WriteHostMemory(res.Memory, data);
            if (res.Kind == PreviewBufferKind.Constant && (ulong)data.Length < res.AllocatedSize)
            {
                int tailLen = checked((int)res.AllocatedSize - data.Length);
                _context.WriteHostMemory(res.Memory, new byte[tailLen], offset: (ulong)data.Length);
            }
            res.ByteSize = res.Kind is PreviewBufferKind.Constant or PreviewBufferKind.StructuredShaderResource
                ? checked((int)res.AllocatedSize)
                : data.Length;
            return;
        }

        CheckResult(_dev.DeviceWaitIdle(_context.Device), "vkDeviceWaitIdle(UpdateBuffer)");
        _dev.DestroyBuffer(_context.Device, res.Buffer, null);
        _dev.FreeMemory(_context.Device, res.Memory, null);
        res.Buffer = 0;
        res.Memory = 0;
        res.AllocatedSize = 0;

        ulong newAlloc = (ulong)data.Length;
        _context.CreateBuffer(
            newAlloc,
            res.Usage,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong newBuf,
            out ulong newMem);
        res.Buffer = newBuf;
        res.Memory = newMem;
        res.AllocatedSize = newAlloc;
        _context.WriteHostMemory(newMem, data);

        res.ByteSize = data.Length;
    }

    public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
    {
        var res = GetBuffer(buffer);
        void* mapped = null;
        CheckResult(_dev.MapMemory(_context.Device, res.Memory, 0, res.AllocatedSize, 0, &mapped), "vkMapMemory(MapDynamicBuffer)");
        if (mapped == null)
        {
            _dev.UnmapMemory(_context.Device, res.Memory);
            throw new InvalidOperationException("Vulkan vkMapMemory returned a null pointer.");
        }
        return (nint)mapped;
    }

    public void UnmapDynamicBuffer(GpuBufferHandle buffer)
    {
        var res = GetBuffer(buffer);
        _dev.UnmapMemory(_context.Device, res.Memory);
    }

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        if (elementCount <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(elementCount), "Compute buffer count and stride must be positive.");
        }

        int byteSize = checked(elementCount * elementStride);
        _context.CreateBuffer(
            (ulong)byteSize,
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong buffer,
            out ulong memory);
        _context.WriteHostMemory(memory, new byte[byteSize]);

        int id = _nextHandleId++;
        _computeBuffers.Add(id, new VkComputeBufferResource(buffer, memory, elementCount, elementStride, byteSize));
        return new GpuComputeBufferHandle(id);
    }

    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
    {
        if (!Capabilities.SupportsAppendBuffer)
        {
            throw new NotSupportedException("This Vulkan device does not support fragment shader storage buffers/atomics.");
        }
        if (capacity <= 0 || elementStride <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Append buffer capacity and stride must be positive.");
        }

        int dataBytes = checked(capacity * elementStride);
        _context.CreateBuffer(
            (ulong)dataBytes,
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong dataBuffer,
            out ulong dataMemory);
        _context.WriteHostMemory(dataMemory, new byte[dataBytes]);

        _context.CreateBuffer(
            sizeof(uint),
            VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong counterBuffer,
            out ulong counterMemory);
        _context.WriteHostMemory(counterMemory, new byte[sizeof(uint)]);

        int id = _nextHandleId++;
        _appendBuffers.Add(id, new VkAppendBufferResource(dataBuffer, dataMemory, counterBuffer, counterMemory, capacity, elementStride));
        return new GpuAppendBufferHandle(id);
    }

    internal byte[] ReadComputeBuffer(GpuComputeBufferHandle handle)
    {
        WaitForCompute();
        var res = GetComputeBuffer(handle);
        var bytes = new byte[res.ByteSize];
        _context.ReadHostMemory(res.Memory, bytes);
        return bytes;
    }

    // -------------------------------------------------------------------------
    // Textures
    // -------------------------------------------------------------------------

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        var res = CreateTextureResourceInternal(desc, initialData, subresources);
        int id = _nextHandleId++;
        _textures.Add(id, res);
        return new GpuTextureHandle(id);
    }

    private VkTextureResource CreateTextureResourceInternal(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        if (desc.Width <= 0 || desc.Height <= 0 || desc.MipLevels <= 0 || desc.ArraySize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(desc), "Invalid texture dimensions.");
        }
        if (desc.Dimension == ShaderPreviewTextureDimension.TextureCubeArray && (desc.ArraySize < 6 || desc.ArraySize % 6 != 0))
        {
            throw new ArgumentOutOfRangeException(nameof(desc),
                $"TextureCubeArray requires ArraySize >= 6 and divisible by 6 (got {desc.ArraySize}).");
        }

        PreviewTextureFormat effectiveFormat = desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm
            ? PreviewTextureFormat.Bgra8Unorm
            : desc.Format;
        ResolvedVkFormat fmt = ResolveTextureFormat(effectiveFormat, desc.Srgb);
        bool generateMips = desc.GenerateMips
            && desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && desc.SampleCount <= 1
            && desc.MipLevels <= 1
            && (desc.Width > 1 || desc.Height > 1)
            && !fmt.IsCompressed
            && !fmt.IsDepth
            && effectiveFormat is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm;
        int effectiveMipLevels = generateMips
            ? PreviewTextureFormatInfo.ComputeFullMipCount(desc.Width, desc.Height)
            : desc.MipLevels;
        PreviewTextureDesc effectiveDesc = generateMips
            ? desc with { MipLevels = effectiveMipLevels }
            : desc;

        uint sampleBits = MapSampleCount(desc.SampleCount);
        uint imageType = desc.Dimension == ShaderPreviewTextureDimension.Texture3D ? VK_IMAGE_TYPE_3D : VK_IMAGE_TYPE_2D;
        uint arrayLayers = desc.Dimension switch
        {
            ShaderPreviewTextureDimension.Cube => 6u,
            ShaderPreviewTextureDimension.TextureCubeArray => (uint)desc.ArraySize,
            ShaderPreviewTextureDimension.Texture2DArray => (uint)desc.ArraySize,
            _ => 1u
        };
        uint depth = desc.Dimension == ShaderPreviewTextureDimension.Texture3D ? (uint)Math.Max(1, desc.Depth) : 1u;
        uint createFlags = desc.Dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray
            ? VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT : 0u;

        _context.QueryFormatFeatures(fmt.VkFormat, out var formatProps);
        uint optFeatures = formatProps.OptimalTilingFeatures;

        uint usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
        if ((optFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT) != 0)
        {
            usage |= VK_IMAGE_USAGE_SAMPLED_BIT;
        }
        if ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ||
            (!fmt.IsDepth && !fmt.IsCompressed && (optFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) != 0))
        {
            if ((optFeatures & VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT) != 0)
            {
                usage |= VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
            }
        }
        if ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 || fmt.IsDepth)
        {
            if ((optFeatures & VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT) != 0)
            {
                usage |= VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT;
            }
        }
        if ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 &&
            (optFeatures & VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT) != 0)
        {
            usage |= VK_IMAGE_USAGE_STORAGE_BIT;
        }

        var imgInfo = new VkImageCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO,
            Flags = createFlags,
            ImageType = imageType,
            Format = fmt.VkFormat,
            Extent = new VkExtent3D { Width = (uint)desc.Width, Height = (uint)desc.Height, Depth = depth },
            MipLevels = (uint)effectiveMipLevels,
            ArrayLayers = arrayLayers,
            Samples = sampleBits,
            Tiling = VK_IMAGE_TILING_OPTIMAL,
            Usage = usage,
            SharingMode = VK_SHARING_MODE_EXCLUSIVE,
            InitialLayout = VK_IMAGE_LAYOUT_UNDEFINED
        };

        _context.CreateImage(imgInfo, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT, out ulong image, out ulong memory);

        ulong sampledView = 0;
        ulong attachmentView = 0;
        try
        {
            uint viewType = desc.Dimension switch
            {
                ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
                ShaderPreviewTextureDimension.Cube => VK_IMAGE_VIEW_TYPE_CUBE,
                ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_CUBE_ARRAY,
                ShaderPreviewTextureDimension.Texture2DArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                _ => VK_IMAGE_VIEW_TYPE_2D
            };

            VkComponentMapping swizzle = desc.Format == PreviewTextureFormat.A8Unorm
                ? new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_ZERO,
                    G = VK_COMPONENT_SWIZZLE_ZERO,
                    B = VK_COMPONENT_SWIZZLE_ZERO,
                    A = VK_COMPONENT_SWIZZLE_R
                }
                : new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_IDENTITY,
                    G = VK_COMPONENT_SWIZZLE_IDENTITY,
                    B = VK_COMPONENT_SWIZZLE_IDENTITY,
                    A = VK_COMPONENT_SWIZZLE_IDENTITY
                };

            uint sampledAspect = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT;
            sampledView = CreateImageViewInternal(image, viewType, fmt.VkFormat, swizzle, sampledAspect, 0, (uint)effectiveMipLevels, 0, arrayLayers);

            // Attachment/storage views must have IDENTITY swizzle per Vulkan specification, single mip level,
            // and include stencil aspect for depth-stencil attachments while keeping 3D images as VK_IMAGE_VIEW_TYPE_3D.
            uint attachAspect = fmt.AspectMask;
            if (desc.Format == PreviewTextureFormat.A8Unorm || attachAspect != sampledAspect || effectiveMipLevels > 1)
            {
                var identity = new VkComponentMapping
                {
                    R = VK_COMPONENT_SWIZZLE_IDENTITY,
                    G = VK_COMPONENT_SWIZZLE_IDENTITY,
                    B = VK_COMPONENT_SWIZZLE_IDENTITY,
                    A = VK_COMPONENT_SWIZZLE_IDENTITY
                };
                uint attachViewType = desc.Dimension switch
                {
                    ShaderPreviewTextureDimension.Texture3D => VK_IMAGE_VIEW_TYPE_3D,
                    ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray => VK_IMAGE_VIEW_TYPE_2D_ARRAY,
                    _ => VK_IMAGE_VIEW_TYPE_2D
                };
                uint attachLayers = desc.Dimension is ShaderPreviewTextureDimension.Texture2DArray or ShaderPreviewTextureDimension.TextureCubeArray ? arrayLayers : 1u;
                attachmentView = CreateImageViewInternal(image, attachViewType, fmt.VkFormat, identity, attachAspect, 0, 1, 0, attachLayers);
            }
            else
            {
                attachmentView = sampledView;
            }

            var res = new VkTextureResource(image, memory, sampledView, attachmentView, effectiveDesc, fmt, arrayLayers, depth, sampleBits, usage);

            if (!initialData.IsEmpty)
            {
                UploadInitialTextureData(res, initialData, subresources);
            }
            else
            {
                uint initialTargetLayout = (usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                    ? VK_IMAGE_LAYOUT_GENERAL
                    : fmt.IsDepth
                        ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
                        : (desc.Usage & PreviewTextureUsage.RenderTarget) != 0
                            ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
                            : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

                _context.ExecuteOneShot(cmd =>
                {
                    _context.TransitionImageLayout(cmd, image, fmt.AspectMask, VK_IMAGE_LAYOUT_UNDEFINED,
                        initialTargetLayout, (uint)effectiveMipLevels, arrayLayers);
                });
                res.CurrentLayout = initialTargetLayout;
            }

            return res;
        }
        catch
        {
            if (attachmentView != 0 && attachmentView != sampledView) _dev.DestroyImageView(_context.Device, attachmentView, null);
            if (sampledView != 0) _dev.DestroyImageView(_context.Device, sampledView, null);
            _dev.DestroyImage(_context.Device, image, null);
            _dev.FreeMemory(_context.Device, memory, null);
            throw;
        }
    }

    private ulong CreateImageViewInternal(
        ulong image,
        uint viewType,
        uint format,
        VkComponentMapping components,
        uint aspectMask,
        uint baseMipLevel,
        uint levelCount,
        uint baseArrayLayer,
        uint layerCount)
    {
        var viewInfo = new VkImageViewCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
            Image = image,
            ViewType = viewType,
            Format = format,
            Components = components,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = aspectMask,
                BaseMipLevel = baseMipLevel,
                LevelCount = levelCount,
                BaseArrayLayer = baseArrayLayer,
                LayerCount = layerCount
            }
        };
        ulong view = 0;
        CheckResult(_dev.CreateImageView(_context.Device, &viewInfo, null, &view), "vkCreateImageView");
        return view;
    }

    private void UploadInitialTextureData(VkTextureResource tex, ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources)
    {
        var desc = tex.Desc;
        var fmt = tex.Format;
        int mips = desc.MipLevels;
        int layers = (int)tex.ArrayLayers;

        var uploadPayloads = new List<(byte[] Bytes, VkBufferImageCopy Region)>();
        ulong totalStagingBytes = 0;

        if (desc.Dimension == ShaderPreviewTextureDimension.Texture3D)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int w = Math.Max(1, desc.Width >> mip);
                int h = Math.Max(1, desc.Height >> mip);
                int d = Math.Max(1, desc.Depth >> mip);
                ReadOnlySpan<byte> mipSlice = GetSubresourceSlice(initialData, subresources, mip);
                if (mipSlice.IsEmpty) continue;

                byte[] prepared = PrepareUploadBytes3D(desc.Format, fmt, mipSlice, w, h, d);
                ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                var region = new VkBufferImageCopy
                {
                    BufferOffset = alignedOffset,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = (uint)mip,
                        BaseArrayLayer = 0,
                        LayerCount = 1
                    },
                    ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = (uint)d }
                };
                uploadPayloads.Add((prepared, region));
                totalStagingBytes = alignedOffset + (ulong)prepared.Length;
            }
        }
        else if (desc.GenerateMips && desc.Dimension == ShaderPreviewTextureDimension.Texture2D && mips > 1 &&
            (subresources.IsEmpty || subresources.Length == 1) &&
            (desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm))
        {
            ReadOnlySpan<byte> mip0Slice = GetSubresourceSlice(initialData, subresources, 0);
            if (!mip0Slice.IsEmpty)
            {
                int tightRowBytes = checked(desc.Width * 4);
                int srcRowPitch = !subresources.IsEmpty && subresources[0].RowPitch > tightRowBytes
                    ? subresources[0].RowPitch
                    : tightRowBytes;
                byte[] mip0Tight = PackTight2D(mip0Slice, desc.Width, desc.Height, 4, srcRowPitch);
                byte[][] generatedChain = GenerateRgba8MipChain(mip0Tight, desc.Width, desc.Height, mips, desc.Srgb);
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    byte[] levelBytes = generatedChain[mip];
                    ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                    var region = new VkBufferImageCopy
                    {
                        BufferOffset = alignedOffset,
                        BufferRowLength = 0,
                        BufferImageHeight = 0,
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                            MipLevel = (uint)mip,
                            BaseArrayLayer = 0,
                            LayerCount = 1
                        },
                        ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
                    };
                    uploadPayloads.Add((levelBytes, region));
                    totalStagingBytes = alignedOffset + (ulong)levelBytes.Length;
                }
            }
        }
        else
        {
            for (int layer = 0; layer < layers; layer++)
            {
                for (int mip = 0; mip < mips; mip++)
                {
                    int w = Math.Max(1, desc.Width >> mip);
                    int h = Math.Max(1, desc.Height >> mip);
                    int subIndex = layer * mips + mip;
                    ReadOnlySpan<byte> slice = GetSubresourceSlice(initialData, subresources, subIndex);
                    if (slice.IsEmpty) continue;

                    byte[] prepared = PrepareUploadBytes2D(desc.Format, fmt, slice, w, h);
                    ulong alignedOffset = AlignUp(totalStagingBytes, 16UL);
                    var region = new VkBufferImageCopy
                    {
                        BufferOffset = alignedOffset,
                        BufferRowLength = 0,
                        BufferImageHeight = 0,
                        ImageSubresource = new VkImageSubresourceLayers
                        {
                            AspectMask = fmt.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                            MipLevel = (uint)mip,
                            BaseArrayLayer = (uint)layer,
                            LayerCount = 1
                        },
                        ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
                    };
                    uploadPayloads.Add((prepared, region));
                    totalStagingBytes = alignedOffset + (ulong)prepared.Length;
                }
            }
        }

        if (uploadPayloads.Count == 0 || totalStagingBytes == 0)
        {
            return;
        }

        _context.CreateBuffer(
            totalStagingBytes,
            VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong stagingBuf,
            out ulong stagingMem);

        try
        {
            void* mapped = null;
            CheckResult(_dev.MapMemory(_context.Device, stagingMem, 0, totalStagingBytes, 0, &mapped), "vkMapMemory(TextureUpload)");
            try
            {
                foreach (var (bytes, region) in uploadPayloads)
                {
                    bytes.CopyTo(new Span<byte>((byte*)mapped + region.BufferOffset, bytes.Length));
                }
            }
            finally
            {
                _dev.UnmapMemory(_context.Device, stagingMem);
            }

            var regions = new VkBufferImageCopy[uploadPayloads.Count];
            for (int i = 0; i < uploadPayloads.Count; i++)
            {
                regions[i] = uploadPayloads[i].Region;
            }

            uint finalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                ? VK_IMAGE_LAYOUT_GENERAL
                : fmt.IsDepth
                    ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                    : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            _context.ExecuteOneShot(cmd =>
            {
                _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
                fixed (VkBufferImageCopy* pRegions = regions)
                {
                    _dev.CmdCopyBufferToImage(cmd, stagingBuf, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        (uint)regions.Length, pRegions);
                }
                _context.TransitionImageLayout(cmd, tex.Image, fmt.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    finalLayout, (uint)mips, tex.ArrayLayers);
            });
            tex.CurrentLayout = finalLayout;
        }
        finally
        {
            _dev.DestroyBuffer(_context.Device, stagingBuf, null);
            _dev.FreeMemory(_context.Device, stagingMem, null);
        }
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        var tex = GetTexture(texture);
        int w = Math.Max(1, tex.Desc.Width >> mipLevel);
        int h = Math.Max(1, tex.Desc.Height >> mipLevel);
        int bpp = PreviewTextureFormatInfo.GetBytesPerBlock(tex.Desc.Format);
        int tightRowBytes = checked(w * bpp);

        byte[] tight;
        if (rowPitch <= tightRowBytes || tex.Format.IsCompressed)
        {
            tight = pixels.ToArray();
        }
        else
        {
            tight = new byte[checked(tightRowBytes * h)];
            for (int y = 0; y < h; y++)
            {
                pixels.Slice(y * rowPitch, tightRowBytes).CopyTo(tight.AsSpan(y * tightRowBytes, tightRowBytes));
            }
        }

        byte[] prepared = PrepareUploadBytes2D(tex.Desc.Format, tex.Format, tight, w, h);

        bool regenerateMips = mipLevel == 0
            && tex.Desc.GenerateMips
            && tex.Desc.MipLevels > 1
            && tex.Desc.Dimension == ShaderPreviewTextureDimension.Texture2D
            && (tex.Desc.Format is PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm);

        if (regenerateMips)
        {
            int mips = tex.Desc.MipLevels;
            byte[][] mipChain = GenerateRgba8MipChain(prepared, w, h, mips, tex.Desc.Srgb);
            var regions = new VkBufferImageCopy[mips];
            ulong totalBytes = 0;
            for (int mip = 0; mip < mips; mip++)
            {
                int mw = Math.Max(1, w >> mip);
                int mh = Math.Max(1, h >> mip);
                ulong offset = AlignUp(totalBytes, 16UL);
                regions[mip] = new VkBufferImageCopy
                {
                    BufferOffset = offset,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = (uint)mip,
                        BaseArrayLayer = (uint)arraySlice,
                        LayerCount = 1
                    },
                    ImageExtent = new VkExtent3D { Width = (uint)mw, Height = (uint)mh, Depth = 1 }
                };
                totalBytes = offset + (ulong)mipChain[mip].Length;
            }

            _context.CreateBuffer(
                totalBytes,
                VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
                VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                out ulong mipStagingBuf,
                out ulong mipStagingMem);
            try
            {
                void* mapped = null;
                CheckResult(_dev.MapMemory(_context.Device, mipStagingMem, 0, totalBytes, 0, &mapped), "vkMapMemory(TextureMipUpload)");
                try
                {
                    for (int mip = 0; mip < mips; mip++)
                    {
                        mipChain[mip].CopyTo(new Span<byte>((byte*)mapped + regions[mip].BufferOffset, mipChain[mip].Length));
                    }
                }
                finally
                {
                    _dev.UnmapMemory(_context.Device, mipStagingMem);
                }

                uint mipFinalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                    ? VK_IMAGE_LAYOUT_GENERAL
                    : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

                nint mipCmd = _context.BeginOneShot();
                _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)mips, tex.ArrayLayers);
                fixed (VkBufferImageCopy* pRegions = regions)
                {
                    _dev.CmdCopyBufferToImage(mipCmd, mipStagingBuf, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                        (uint)mips, pRegions);
                }
                _context.TransitionImageLayout(mipCmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    mipFinalLayout, (uint)mips, tex.ArrayLayers);
                _context.EndAndSubmitOneShot();
                tex.CurrentLayout = mipFinalLayout;
            }
            finally
            {
                _dev.DestroyBuffer(_context.Device, mipStagingBuf, null);
                _dev.FreeMemory(_context.Device, mipStagingMem, null);
            }
            return;
        }

        _context.CreateBuffer(
            (ulong)prepared.Length,
            VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out ulong stagingBuf,
            out ulong stagingMem);

        try
        {
            _context.WriteHostMemory(stagingMem, prepared);
            var region = new VkBufferImageCopy
            {
                BufferOffset = 0,
                BufferRowLength = 0,
                BufferImageHeight = 0,
                ImageSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = tex.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                    MipLevel = (uint)mipLevel,
                    BaseArrayLayer = (uint)arraySlice,
                    LayerCount = 1
                },
                ImageExtent = new VkExtent3D { Width = (uint)w, Height = (uint)h, Depth = 1 }
            };

            uint finalLayout = (tex.Usage & VK_IMAGE_USAGE_STORAGE_BIT) != 0
                ? VK_IMAGE_LAYOUT_GENERAL
                : tex.Format.IsDepth
                    ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL
                    : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;

            nint cmd = _context.BeginOneShot();
            _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            _dev.CmdCopyBufferToImage(cmd, stagingBuf, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
            _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                finalLayout, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            _context.EndAndSubmitOneShot();
            tex.CurrentLayout = finalLayout;
        }
        finally
        {
            _dev.DestroyBuffer(_context.Device, stagingBuf, null);
            _dev.FreeMemory(_context.Device, stagingMem, null);
        }
    }

    // -------------------------------------------------------------------------
    // Samplers
    // -------------------------------------------------------------------------

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        uint MapAddressMode(int wrapMode) => desc.BorderZero
            ? VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_BORDER
            : wrapMode switch
            {
                0 => VK_SAMPLER_ADDRESS_MODE_REPEAT,
                1 => VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                2 => VK_SAMPLER_ADDRESS_MODE_MIRRORED_REPEAT,
                3 => _caps.SupportsMirrorClampToEdge ? VK_SAMPLER_ADDRESS_MODE_MIRROR_CLAMP_TO_EDGE : VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                _ => throw new InvalidDataException($"Invalid sampler wrap mode {wrapMode}.")
            };

        uint addressModeU = MapAddressMode(desc.EffectiveWrapU);
        uint addressModeV = MapAddressMode(desc.EffectiveWrapV);
        uint addressModeW = MapAddressMode(desc.EffectiveWrapW);

        bool useAniso = desc.FilterMode > 0 && desc.Anisotropy > 1 && _caps.SupportsAnisotropy;
        (uint magFilter, uint minFilter, uint mipmapMode) = useAniso
            ? (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_LINEAR)
            : desc.FilterMode switch
            {
                0 => (VK_FILTER_NEAREST, VK_FILTER_NEAREST, VK_SAMPLER_MIPMAP_MODE_NEAREST),
                1 => (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_NEAREST),
                2 => (VK_FILTER_LINEAR, VK_FILTER_LINEAR, VK_SAMPLER_MIPMAP_MODE_LINEAR),
                _ => throw new InvalidDataException($"Invalid sampler filter mode {desc.FilterMode}.")
            };

        var createInfo = new VkSamplerCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
            MagFilter = magFilter,
            MinFilter = minFilter,
            MipmapMode = mipmapMode,
            AddressModeU = addressModeU,
            AddressModeV = addressModeV,
            AddressModeW = addressModeW,
            MipLodBias = desc.MipBias,
            AnisotropyEnable = useAniso ? VK_TRUE : VK_FALSE,
            MaxAnisotropy = useAniso ? Math.Clamp(desc.Anisotropy, 1f, _caps.MaxAnisotropy) : 1f,
            CompareEnable = desc.Comparison ? VK_TRUE : VK_FALSE,
            CompareOp = desc.Comparison ? MapCompareOp(desc.ComparisonFunc) : VK_COMPARE_OP_ALWAYS,
            MinLod = 0f,
            MaxLod = VK_LOD_CLAMP_NONE,
            BorderColor = VK_BORDER_COLOR_FLOAT_TRANSPARENT_BLACK
        };

        ulong sampler = 0;
        CheckResult(_dev.CreateSampler(_context.Device, &createInfo, null, &sampler), "vkCreateSampler");

        int id = _nextHandleId++;
        _samplers.Add(id, new VkSamplerResource(sampler, desc));
        return new GpuSamplerHandle(id);
    }

    // -------------------------------------------------------------------------
    // Graphics & Compute Pipelines (Zero-Conversion Native SPIR-V)
    // -------------------------------------------------------------------------

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);

        if ((desc.Hull != null || desc.Domain != null || desc.NativeHull != null || desc.NativeDomain != null) &&
            !_caps.SupportsTessellationShader)
        {
            throw new NotSupportedException("This Vulkan device does not support tessellation shaders.");
        }
        if ((desc.Geometry != null || desc.NativeGeometry != null) && !_caps.SupportsGeometryShader)
        {
            throw new NotSupportedException("This Vulkan device does not support geometry shaders.");
        }

        var stages = new List<CompiledSpirVStage>(5);
        ulong[] setLayouts = [];
        ulong pipelineLayout = 0;

        try
        {
            stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Vertex, VK_SHADER_STAGE_VERTEX_BIT, desc.NativeVertex, desc.Vertex, required: true)!);

            if (desc.NativeHull != null || desc.Hull != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Hull, VK_SHADER_STAGE_TESSELLATION_CONTROL_BIT, desc.NativeHull, desc.Hull, required: true)!);
            }
            if (desc.NativeDomain != null || desc.Domain != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Domain, VK_SHADER_STAGE_TESSELLATION_EVALUATION_BIT, desc.NativeDomain, desc.Domain, required: true)!);
            }
            if (desc.NativeGeometry != null || desc.Geometry != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Geometry, VK_SHADER_STAGE_GEOMETRY_BIT, desc.NativeGeometry, desc.Geometry, required: true)!);
            }
            if (desc.NativeFragment != null || desc.Fragment != null)
            {
                stages.Add(CompileSpirVStage(ShaderPreviewProgramKind.Pixel, VK_SHADER_STAGE_FRAGMENT_BIT, desc.NativeFragment, desc.Fragment, required: true)!);
            }

            var mergedSets = MergeDescriptorBindings(stages);
            (setLayouts, pipelineLayout) = CreateDescriptorAndPipelineLayouts(mergedSets);

            var vertexStage = stages[0];
            var resolvedAttrs = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout);
            var vertexInputs = BuildVertexAttributeDescriptions(vertexStage.Reflection.VertexInputs, resolvedAttrs, desc.VertexStride,
                desc.VertexLayout, desc.Vertex.VertexChannels);
            var vertexBindings = BuildVertexBindingDescriptions(vertexInputs, desc.VertexStride, desc.VertexLayout);
            int patchControlPoints = stages.Select(s => s.Reflection.OutputVertices).FirstOrDefault(v => v > 0);
            if (patchControlPoints <= 0) patchControlPoints = 3;

            var resource = new VkGraphicsPipelineResource(
                desc,
                stages,
                mergedSets,
                setLayouts,
                pipelineLayout,
                vertexBindings,
                vertexInputs,
                patchControlPoints);

            int id = _nextHandleId++;
            _graphicsPipelines.Add(id, resource);
            return new GpuGraphicsPipelineHandle(id);
        }
        catch
        {
            if (pipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, pipelineLayout, null);
            foreach (ulong layout in setLayouts)
            {
                if (layout != 0) _dev.DestroyDescriptorSetLayout(_context.Device, layout, null);
            }
            foreach (var stage in stages)
            {
                if (stage.Module != 0) _dev.DestroyShaderModule(_context.Device, stage.Module, null);
            }
            throw;
        }
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (!_caps.SupportsCompute)
        {
            throw new NotSupportedException("This Vulkan device does not expose a compute-capable queue.");
        }

        CompiledSpirVStage? computeStage = null;
        ulong[] setLayouts = [];
        ulong pipelineLayout = 0;
        ulong pipeline = 0;
        var stringAllocs = new List<nint>(1);

        try
        {
            computeStage = CompileSpirVStage(ShaderPreviewProgramKind.Compute, VK_SHADER_STAGE_COMPUTE_BIT,
                desc.NativeCompute, desc.Kernel?.Stage, required: true)!;

            var mergedSets = MergeDescriptorBindings([computeStage]);
            (setLayouts, pipelineLayout) = CreateDescriptorAndPipelineLayouts(mergedSets);

            byte* entryPtr = AllocAsciiString(computeStage.EntryPoint, stringAllocs);
            var createInfo = new VkComputePipelineCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                Stage = new VkPipelineShaderStageCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                    Stage = VK_SHADER_STAGE_COMPUTE_BIT,
                    Module = computeStage.Module,
                    PName = entryPtr
                },
                Layout = pipelineLayout,
                BasePipelineIndex = -1
            };

            CheckResult(_dev.CreateComputePipelines(_context.Device, _context.PipelineCache, 1, &createInfo, null, &pipeline),
                "vkCreateComputePipelines");

            int id = _nextHandleId++;
            _computePipelines.Add(id, new VkComputePipelineResource(desc, computeStage, mergedSets, setLayouts, pipelineLayout, pipeline));
            return new GpuComputePipelineHandle(id);
        }
        catch
        {
            if (pipeline != 0) _dev.DestroyPipeline(_context.Device, pipeline, null);
            if (pipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, pipelineLayout, null);
            foreach (ulong layout in setLayouts)
            {
                if (layout != 0) _dev.DestroyDescriptorSetLayout(_context.Device, layout, null);
            }
            if (computeStage != null && computeStage.Module != 0)
            {
                _dev.DestroyShaderModule(_context.Device, computeStage.Module, null);
            }
            throw;
        }
        finally
        {
            foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
        }
    }

    private CompiledSpirVStage? CompileSpirVStage(
        ShaderPreviewProgramKind programKind,
        uint vkStageBit,
        PreviewNativeShaderStage? nativeStage,
        ShaderPreviewStage? legacyStage,
        bool required)
    {
        byte[]? bytecode = nativeStage is null ? legacyStage?.Bytecode : nativeStage.Bytecode;
        string requestedEntry = nativeStage is null ? legacyStage?.EntryPoint ?? "main" : nativeStage.EntryPoint;

        if (bytecode == null || bytecode.Length == 0)
        {
            if (required)
            {
                throw new NotSupportedException(
                    $"Missing Vulkan shader payload for {programKind}.");
            }
            return null;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(requestedEntry);
        byte[] source = bytecode;
        bytecode = _translator.Resolve(source, nativeStage?.IrFormat, programKind, requestedEntry);
        SpirVReflection reflection = ReflectSpirV(bytecode, programKind, nativeStage?.RuntimeTextureCount ?? 0);
        string entryPoint = ResolveEntryPoint(reflection, programKind, requestedEntry);
        ulong module = _context.CreateShaderModule(bytecode);
        return new CompiledSpirVStage(programKind, vkStageBit, module, entryPoint, reflection, legacyStage,
            !ReferenceEquals(source, bytecode), source.AsSpan().StartsWith("DXBC"u8));
    }

    private static string ResolveEntryPoint(SpirVReflection reflection, ShaderPreviewProgramKind kind, string requested)
    {
        uint expectedModel = kind switch
        {
            ShaderPreviewProgramKind.Vertex => 0u,
            ShaderPreviewProgramKind.Hull => 1u,
            ShaderPreviewProgramKind.Domain => 2u,
            ShaderPreviewProgramKind.Geometry => 3u,
            ShaderPreviewProgramKind.Pixel => 4u,
            ShaderPreviewProgramKind.Compute => 5u,
            _ => throw new NotSupportedException($"Unsupported SPIR-V stage {kind}.")
        };

        foreach (var ep in reflection.EntryPoints)
        {
            if (ep.ExecutionModel == expectedModel && ep.Name.Equals(requested, StringComparison.Ordinal))
            {
                return ep.Name;
            }
        }
        throw new InvalidDataException($"SPIR-V entry point '{requested}' for {kind} was not found.");
    }

    // -------------------------------------------------------------------------
    // Clears & Bindings
    // -------------------------------------------------------------------------

    public void ClearBindings()
    {
        _boundConstantBuffers.Clear();
        _boundTextures.Clear();
        _boundSamplers.Clear();
        _boundStructuredBuffers.Clear();
        _boundComputeOutputBuffers.Clear();
        _boundComputeOutputTextures.Clear();
        Array.Clear(_boundVertexStreams);
        _boundVertexStreamCount = 0;
        _boundIndexBuffer = null;
        _boundIndexByteOffset = 0;
        _activeGraphicsPipeline = null;
        _activeComputePipeline = null;
        _activeRenderPass = default;
    }

    public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
        float background = 0.18f, float depthValue = 1f)
    {
        if (colorTarget.IsValid)
        {
            ClearColor(colorTarget, new NumericsVector4(background, background, background, 1f));
        }
        if (depthTarget.IsValid)
        {
            ClearDepth(depthTarget, depthValue, clearStencil: true);
        }
        if (showBackgroundPattern && colorTarget.IsValid)
        {
            ClearBackgroundTiles(colorTarget, size);
        }
    }

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
        ClearColorInternal(colorTarget, color, arraySlice: -1, mipLevel: 0, clearAllMips: true);

    public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
        ClearColorInternal(colorTarget, color, arraySlice, mipLevel, clearAllMips: false);

    private void ClearColorInternal(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel, bool clearAllMips)
    {
        var tex = GetTexture(colorTarget);
        if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
        {
            // Vulkan spec forbids vkCmdClearColorImage on multisampled images; clear via render pass attachment.
            ClearMsaaColorTarget(tex, color);
            return;
        }

        var clearVal = new VkClearColorValue
        {
            Float0 = color.X,
            Float1 = color.Y,
            Float2 = color.Z,
            Float3 = color.W
        };
        var range = new VkImageSubresourceRange
        {
            AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
            BaseMipLevel = clearAllMips ? 0u : checked((uint)mipLevel),
            LevelCount = clearAllMips ? (uint)tex.Desc.MipLevels : 1u,
            BaseArrayLayer = arraySlice >= 0 ? checked((uint)arraySlice) : 0u,
            LayerCount = arraySlice >= 0 ? 1u : tex.ArrayLayers
        };

        nint cmd = _context.BeginOneShot();
        _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        _dev.CmdClearColorImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clearVal, 1, &range);
        _context.EndAndSubmitOneShot();
        tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    }

    private void ClearMsaaColorTarget(VkTextureResource tex, NumericsVector4 color)
    {
        ulong rp = GetOrCreateRenderPass(new RenderPassKey(
            [tex.Format.VkFormat],
            VK_FORMAT_UNDEFINED,
            tex.SampleCountBits,
            clearColorOnLoad: true,
            clearDepthOnLoad: false));

        ulong fb = CreateTemporaryFramebuffer(rp, [tex.AttachmentView], (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
        try
        {
            var clearVal = new VkClearValue
            {
                Color = new VkClearColorValue { Float0 = color.X, Float1 = color.Y, Float2 = color.Z, Float3 = color.W }
            };
            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = rp,
                Framebuffer = fb,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
                ClearValueCount = 1,
                PClearValues = &clearVal
            };

            nint cmd = _context.BeginOneShot();
            _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
            _dev.CmdEndRenderPass(cmd);
            _context.EndAndSubmitOneShot();
            tex.CurrentLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        }
        finally
        {
            _dev.DestroyFramebuffer(_context.Device, fb, null);
        }
    }

    public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false)
    {
        var tex = GetTexture(depthTarget);
        if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
        {
            ClearMsaaDepthTarget(tex, value);
            return;
        }

        uint aspect = clearStencil ? tex.Format.AspectMask : VK_IMAGE_ASPECT_DEPTH_BIT;
        var clearVal = new VkClearDepthStencilValue { Depth = value, Stencil = 0 };
        var range = new VkImageSubresourceRange
        {
            AspectMask = aspect,
            BaseMipLevel = 0,
            LevelCount = (uint)tex.Desc.MipLevels,
            BaseArrayLayer = 0,
            LayerCount = tex.ArrayLayers
        };

        nint cmd = _context.BeginOneShot();
        _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
        _dev.CmdClearDepthStencilImage(cmd, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, &clearVal, 1, &range);
        _context.EndAndSubmitOneShot();
        tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    }

    private void ClearMsaaDepthTarget(VkTextureResource tex, float value)
    {
        ulong rp = GetOrCreateRenderPass(new RenderPassKey(
            [],
            tex.Format.VkFormat,
            tex.SampleCountBits,
            clearColorOnLoad: false,
            clearDepthOnLoad: true));

        ulong fb = CreateTemporaryFramebuffer(rp, [tex.AttachmentView], (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
        try
        {
            var clearVal = new VkClearValue
            {
                DepthStencil = new VkClearDepthStencilValue { Depth = value, Stencil = 0 }
            };
            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = rp,
                Framebuffer = fb,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } },
                ClearValueCount = 1,
                PClearValues = &clearVal
            };

            nint cmd = _context.BeginOneShot();
            _context.TransitionImageLayout(cmd, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
            _dev.CmdEndRenderPass(cmd);
            _context.EndAndSubmitOneShot();
            tex.CurrentLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
        }
        finally
        {
            _dev.DestroyFramebuffer(_context.Device, fb, null);
        }
    }

    private void ClearBackgroundTiles(GpuTextureHandle colorTarget, int size)
    {
        var tex = GetTexture(colorTarget);
        const int tiles = 8;
        int clampedWidth = Math.Min(size, tex.Desc.Width);
        int clampedHeight = Math.Min(size, tex.Desc.Height);
        if (clampedWidth <= 0 || clampedHeight <= 0)
        {
            return;
        }

        ulong rp = GetOrCreateRenderPass(new RenderPassKey(
            [tex.Format.VkFormat],
            VK_FORMAT_UNDEFINED,
            tex.SampleCountBits,
            clearColorOnLoad: false,
            clearDepthOnLoad: false));

        ulong fb = CreateTemporaryFramebuffer(rp, [tex.AttachmentView], (uint)tex.Desc.Width, (uint)tex.Desc.Height, tex.ArrayLayers);
        try
        {
            var clearAtt = new VkClearAttachment
            {
                AspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                ColorAttachment = 0,
                ClearValue = new VkClearValue
                {
                    Color = new VkClearColorValue { Float0 = 0.32f, Float1 = 0.35f, Float2 = 0.40f, Float3 = 1f }
                }
            };

            VkClearRect* rects = stackalloc VkClearRect[32];
            int rectCount = 0;
            for (int row = 0; row < tiles; row++)
            {
                int top = Math.Min(clampedHeight, row * size / tiles);
                int bottom = Math.Min(clampedHeight, (row + 1) * size / tiles);
                if (bottom <= top) continue;

                for (int col = row % 2; col < tiles; col += 2)
                {
                    int left = Math.Min(clampedWidth, col * size / tiles);
                    int right = Math.Min(clampedWidth, (col + 1) * size / tiles);
                    if (right <= left) continue;

                    rects[rectCount++] = new VkClearRect
                    {
                        Rect = new VkRect2D
                        {
                            Offset = new VkOffset2D { X = left, Y = top },
                            Extent = new VkExtent2D { Width = (uint)(right - left), Height = (uint)(bottom - top) }
                        },
                        BaseArrayLayer = 0,
                        LayerCount = tex.ArrayLayers
                    };
                }
            }

            if (rectCount == 0)
            {
                return;
            }

            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = rp,
                Framebuffer = fb,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height } }
            };

            nint cmd = _context.BeginOneShot();
            _context.TransitionImageLayout(cmd, tex.Image, VK_IMAGE_ASPECT_COLOR_BIT, tex.CurrentLayout,
                VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
            _dev.CmdBeginRenderPass(cmd, &beginInfo, VK_SUBPASS_CONTENTS_INLINE);
            _dev.CmdClearAttachments(cmd, 1, &clearAtt, (uint)rectCount, rects);
            _dev.CmdEndRenderPass(cmd);
            _context.EndAndSubmitOneShot();
            tex.CurrentLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
        }
        finally
        {
            _dev.DestroyFramebuffer(_context.Device, fb, null);
        }
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        WaitForCompute();
        var res = GetComputeBuffer(buffer);
        _context.WriteHostMemory(res.Memory, new byte[res.ByteSize]);
    }

    public void ClearComputeOutput(GpuTextureHandle texture)
    {
        ClearColor(texture, NumericsVector4.Zero);
    }

    // -------------------------------------------------------------------------
    // Render Pass, Geometry & Resource Binding
    // -------------------------------------------------------------------------

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        _activeGraphicsPipeline = GetGraphicsPipeline(pass.Pipeline);
        _activeComputePipeline = null;
        _activeRenderPass = pass;

        if (pass.AppendTarget.IsValid)
        {
            var append = GetAppendBuffer(pass.AppendTarget);
            _context.WriteHostMemory(append.CounterMemory, new byte[sizeof(uint)]);
        }
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
        SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset: 0);

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        if (vertexBuffer.IsValid)
        {
            _boundVertexStreams[0] = new BoundVertexStream(GetBuffer(vertexBuffer), vertexStride, 0);
            _boundVertexStreamCount = 1;
        }
        else
        {
            Array.Clear(_boundVertexStreams);
            _boundVertexStreamCount = 0;
        }
        _boundIndexBuffer = indexBuffer.IsValid ? GetBuffer(indexBuffer) : null;
        _boundIndexByteOffset = indexBuffer.IsValid ? indexByteOffset : 0;
        _activeTopology = topology;
    }

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer) =>
        SetVertexStreams(streams, indexBuffer, indexByteOffset: 0);

    public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
    {
        if (indexByteOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(indexByteOffset), "Index buffer byte offset must be non-negative.");
        }
        if (streams.Length > _boundVertexStreams.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(streams),
                $"Vulkan preview supports at most {_boundVertexStreams.Length} simultaneous vertex streams.");
        }
        for (int i = 0; i < streams.Length; i++)
        {
            var s = streams[i];
            _boundVertexStreams[i] = new BoundVertexStream(s.Buffer.IsValid ? GetBuffer(s.Buffer) : null, s.Stride, s.Offset);
        }
        _boundVertexStreamCount = streams.Length;
        if (indexBuffer.IsValid)
        {
            _boundIndexBuffer = GetBuffer(indexBuffer);
            _boundIndexByteOffset = indexByteOffset;
        }
    }

    public void SetTopology(PreviewPrimitiveTopology topology) => _activeTopology = topology;

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        _activeComputePipeline = GetComputePipeline(pipeline);
        _activeGraphicsPipeline = null;
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        _boundConstantBuffers[(stage, slot)] = new BoundConstantBuffer(buffer, 0, 0);

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        _boundConstantBuffers[(stage, slot)] = new BoundConstantBuffer(buffer, byteOffset, byteSize);
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) =>
        _boundTextures[(stage, slot)] = texture;

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) =>
        _boundSamplers[(stage, slot)] = sampler;

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromBuffer(buffer);

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromComputeBuffer(buffer);

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) =>
        _boundStructuredBuffers[(stage, slot)] = BoundStructuredSource.FromAppendBuffer(buffer);

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) =>
        _boundComputeOutputBuffers[slot] = buffer;

    public void SetComputeOutput(int slot, GpuTextureHandle texture) =>
        _boundComputeOutputTextures[slot] = texture;

    // -------------------------------------------------------------------------
    // Drawing & Compute Dispatch
    // -------------------------------------------------------------------------

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        _context.CreateBuffer(checked((uint)(drawCount * IndirectStride)), VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT, out ulong buffer, out ulong memory);
        int id = _nextHandleId++;
        _indirectBuffers.Add(id, new IndirectBuffer(buffer, memory, drawCount));
        return new GpuIndirectBufferHandle(id);
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data)
    {
        var args = _indirectBuffers[argsBuffer.Id];
        if (data.IsEmpty || data.Length % 5 != 0 || data.Length / 5 > args.Capacity)
            throw new ArgumentException("Expected complete VkDrawIndexedIndirectCommand records within buffer capacity.", nameof(data));
        if (!_caps.DrawIndirectFirstInstance)
            for (int i = 4; i < data.Length; i += 5)
                if (data[i] != 0) throw new NotSupportedException("drawIndirectFirstInstance is unavailable.");
        args.Written = 0;
        _context.WriteHostMemory(args.Memory, MemoryMarshal.AsBytes(data));
        args.Written = data.Length / 5;
    }

    public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle)
    {
        if (!_indirectBuffers.Remove(handle.Id, out var args)) return;
        _dev.DestroyBuffer(_context.Device, args.Buffer, null);
        _dev.FreeMemory(_context.Device, args.Memory, null);
    }

    public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
        MultiDrawIndexedIndirect(argsBuffer, byteOffset, 1);

    public void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
        DrawIndirectRange(argsBuffer, byteOffset, drawCount);

    public void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset,
        GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount)
    {
        if (!Capabilities.SupportsIndirectCount) throw new NotSupportedException("drawIndirectCount is unavailable.");
        var counts = GetComputeBuffer(counter);
        if (counterOffset < 0 || (counterOffset & 3) != 0 || counterOffset > counts.ByteSize - sizeof(uint))
            throw new ArgumentOutOfRangeException(nameof(counterOffset));
        DrawIndirectRange(argsBuffer, byteOffset, maxDrawCount, counts.Buffer, (ulong)counterOffset);
    }

    public void DrawIndexedIndirectParallel(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount, int workers)
    {
        if (workers < 2 || workers > 32 || workers > drawCount) throw new ArgumentOutOfRangeException(nameof(workers));
        DrawIndirectRange(argsBuffer, byteOffset, drawCount, workers: workers);
    }

    private void DrawIndirectRange(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount,
        ulong counter = 0, ulong counterOffset = 0, int workers = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        if (workers == 0 && drawCount > 1 && drawCount > Capabilities.MaxMultiDrawIndirectCount)
            throw new NotSupportedException($"Requested {drawCount} draws exceed the enabled multiDrawIndirect limit.");
        var args = _indirectBuffers[argsBuffer.Id];
        if (byteOffset < 0 || byteOffset % IndirectStride != 0 || byteOffset / IndirectStride > args.Written - drawCount)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Draw range must cover initialized, complete indirect commands.");
        if (_activeGraphicsPipeline is null || _boundVertexStreamCount == 0 || _boundIndexBuffer is null)
            throw new InvalidOperationException("Indexed indirect drawing requires a pipeline, vertex and index buffers.");
        ExecuteGraphicsDraw(_activeGraphicsPipeline, true, drawCount, 0, true, null,
            indirectBuffer: args.Buffer, indirectOffset: (ulong)byteOffset, counter: counter, counterOffset: counterOffset, workers: workers);
    }

    public void DrawIndexed(int indexCount, int startIndex = 0)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexed.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexed.");
        }
        ExecuteGraphicsDraw(pipeline, indexed: true, count: indexCount, startIndex: startIndex, useVertexBuffer: true, topologyOverride: null);
    }

    public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (indexCount <= 0 || instanceCount <= 0)
        {
            return;
        }
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawIndexedInstanced.");
        if (_boundVertexStreamCount == 0 || _boundIndexBuffer == null)
        {
            throw new InvalidOperationException("Vertex and index buffers must be bound before DrawIndexedInstanced.");
        }
        ExecuteGraphicsDraw(pipeline, indexed: true, count: indexCount, startIndex: startIndex, useVertexBuffer: true,
            topologyOverride: null, instanceCount: instanceCount, baseVertex: baseVertex, startInstance: startInstance);
    }

    public void DrawVertices(int vertexCount)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawVertices.");
        ExecuteGraphicsDraw(pipeline, indexed: false, count: vertexCount, startIndex: 0, useVertexBuffer: _boundVertexStreamCount > 0 && pipeline.VertexAttributes.Length > 0, topologyOverride: null);
    }

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var pipeline = _activeGraphicsPipeline ?? throw new InvalidOperationException("No active graphics pipeline for DrawAppendPoints.");
        var append = GetAppendBuffer(appendBuffer);

        Span<byte> counterBytes = stackalloc byte[sizeof(uint)];
        _context.ReadHostMemory(append.CounterMemory, counterBytes);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(counterBytes);
        int drawCount = (int)Math.Min(count, (uint)append.Capacity);
        if (drawCount <= 0)
        {
            return;
        }

        ExecuteGraphicsDraw(pipeline, indexed: false, count: drawCount, startIndex: 0, useVertexBuffer: false, topologyOverride: PreviewPrimitiveTopology.PointList);
    }

    private void ExecuteGraphicsDraw(
        VkGraphicsPipelineResource pipeline,
        bool indexed,
        int count,
        int startIndex,
        bool useVertexBuffer,
        PreviewPrimitiveTopology? topologyOverride,
        int instanceCount = 1,
        int baseVertex = 0,
        int startInstance = 0,
        ulong indirectBuffer = 0,
        ulong indirectOffset = 0,
        ulong counter = 0,
        ulong counterOffset = 0,
        int workers = 0)
    {
        if (count <= 0)
        {
            return;
        }

        Span<GpuTextureHandle> colorHandles = stackalloc GpuTextureHandle[8];
        int colorCount = _activeRenderPass.CopyColorTargets(colorHandles);
        var colorTargets = new VkTextureResource[colorCount];
        var colorFormats = new uint[colorCount];
        uint sampleBits = VK_SAMPLE_COUNT_1_BIT;
        uint fbWidth = (uint)Math.Max(1, _activeRenderPass.ViewportWidth);
        uint fbHeight = (uint)Math.Max(1, _activeRenderPass.ViewportHeight);
        uint fbLayers = uint.MaxValue;

        bool useSubresourceView = _activeRenderPass.RenderTargetArraySlice >= 0 || _activeRenderPass.RenderTargetMipSlice > 0;
        for (int i = 0; i < colorCount; i++)
        {
            var tex = GetTexture(colorHandles[i]);
            colorTargets[i] = tex;
            colorFormats[i] = tex.Format.VkFormat;
            sampleBits = tex.SampleCountBits;
            int mip = i == 0 && useSubresourceView ? _activeRenderPass.RenderTargetMipSlice : 0;
            fbWidth = (uint)Math.Max(1, tex.Desc.Width >> mip);
            fbHeight = (uint)Math.Max(1, tex.Desc.Height >> mip);
            uint targetLayers = i == 0 && _activeRenderPass.RenderTargetArraySlice >= 0 ? 1u : tex.ArrayLayers;
            fbLayers = Math.Min(fbLayers, targetLayers);
        }

        VkTextureResource? depthTarget = _activeRenderPass.DepthTarget.IsValid ? GetTexture(_activeRenderPass.DepthTarget) : null;
        uint depthFormat = depthTarget?.Format.VkFormat ?? VK_FORMAT_UNDEFINED;
        if (depthTarget != null)
        {
            if (colorCount == 0)
            {
                sampleBits = depthTarget.SampleCountBits;
                fbWidth = (uint)depthTarget.Desc.Width;
                fbHeight = (uint)depthTarget.Desc.Height;
            }
            fbLayers = Math.Min(fbLayers, depthTarget.ArrayLayers);
        }
        if (fbLayers == uint.MaxValue || fbLayers == 0)
        {
            fbLayers = 1;
        }

        var rpKey = new RenderPassKey(colorFormats, depthFormat, sampleBits, clearColorOnLoad: false, clearDepthOnLoad: false);
        ulong renderPass = GetOrCreateRenderPass(rpKey);

        PreviewPrimitiveTopology topology = topologyOverride ?? _activeTopology;
        ulong vkPipeline = GetOrCreateCompiledGraphicsPipeline(pipeline, rpKey, renderPass, topology, depthTarget != null, depthTarget?.Format.HasStencil == true);

        var attachmentViews = new ulong[colorCount + (depthTarget != null ? 1 : 0)];
        for (int i = 0; i < colorCount; i++)
        {
            attachmentViews[i] = i == 0 && useSubresourceView
                ? GetOrCreateSubresourceAttachmentView(colorTargets[i], _activeRenderPass.RenderTargetArraySlice, _activeRenderPass.RenderTargetMipSlice)
                : colorTargets[i].AttachmentView;
        }
        if (depthTarget != null) attachmentViews[colorCount] = depthTarget.AttachmentView;

        ulong framebuffer = CreateTemporaryFramebuffer(renderPass, attachmentViews, fbWidth, fbHeight, fbLayers);
        var allocatedSets = new List<(ulong Pool, ulong Set)>();
        var sampledTexturesToTransition = new List<VkTextureResource>();
        var storageTexturesToTransition = new List<VkTextureResource>();

        try
        {
            ulong[] descriptorSets = AllocateAndWriteDescriptorSets(
                pipeline.SetLayouts,
                pipeline.DescriptorSets,
                isCompute: false,
                allocatedSets,
                sampledTexturesToTransition,
                storageTexturesToTransition);

            // DXBC produces Direct3D clip coordinates. Vulkan 1.1 negative height
            // preserves the viewport rectangle while applying the D3D Y convention.
            bool d3dViewport = pipeline.Stages[0].FromDxbc;
            var viewport = new VkViewport
            {
                X = _activeRenderPass.ViewportX,
                Y = _activeRenderPass.ViewportY + (d3dViewport ? _activeRenderPass.ViewportHeight : 0),
                Width = _activeRenderPass.ViewportWidth,
                Height = d3dViewport ? -_activeRenderPass.ViewportHeight : _activeRenderPass.ViewportHeight,
                MinDepth = 0f,
                MaxDepth = 1f
            };
            var scissor = new VkRect2D
            {
                Offset = new VkOffset2D { X = Math.Max(0, _activeRenderPass.ViewportX), Y = Math.Max(0, _activeRenderPass.ViewportY) },
                Extent = new VkExtent2D { Width = (uint)Math.Max(1, _activeRenderPass.ViewportWidth), Height = (uint)Math.Max(1, _activeRenderPass.ViewportHeight) }
            };

            var beginInfo = new VkRenderPassBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                RenderPass = renderPass,
                Framebuffer = framebuffer,
                RenderArea = new VkRect2D { Extent = new VkExtent2D { Width = fbWidth, Height = fbHeight } }
            };

            nint cmd = _context.BeginOneShot();
            foreach (var st in sampledTexturesToTransition)
            {
                uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                _context.TransitionImageLayout(cmd, st.Image, st.Format.AspectMask, st.CurrentLayout,
                    targetLayout, (uint)st.Desc.MipLevels, st.ArrayLayers);
                st.CurrentLayout = targetLayout;
            }
            foreach (var st in storageTexturesToTransition)
            {
                _context.TransitionImageLayout(cmd, st.Image, st.Format.AspectMask, st.CurrentLayout,
                    VK_IMAGE_LAYOUT_GENERAL, (uint)st.Desc.MipLevels, st.ArrayLayers);
                st.CurrentLayout = VK_IMAGE_LAYOUT_GENERAL;
            }
            foreach (var ct in colorTargets)
            {
                _context.TransitionImageLayout(cmd, ct.Image, VK_IMAGE_ASPECT_COLOR_BIT, ct.CurrentLayout,
                    VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, (uint)ct.Desc.MipLevels, ct.ArrayLayers);
                ct.CurrentLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
            }
            if (depthTarget != null)
            {
                _context.TransitionImageLayout(cmd, depthTarget.Image, depthTarget.Format.AspectMask, depthTarget.CurrentLayout,
                    VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, (uint)depthTarget.Desc.MipLevels, depthTarget.ArrayLayers);
                depthTarget.CurrentLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL;
            }

            _dev.CmdBeginRenderPass(cmd, &beginInfo, workers == 0 ? VK_SUBPASS_CONTENTS_INLINE : 1u);
            if (workers == 0)
            {
                RecordDraw(cmd, pipeline, vkPipeline, viewport, scissor, descriptorSets, useVertexBuffer, indexed,
                    count, instanceCount, startIndex, baseVertex, startInstance, indirectBuffer, indirectOffset, counter, counterOffset, false);
            }
            else
            {
                RecordParallel(cmd, workers, pipeline, vkPipeline, viewport, scissor, descriptorSets,
                    renderPass, framebuffer, count, indirectBuffer, indirectOffset);
            }
            _dev.CmdEndRenderPass(cmd);
            _context.EndAndSubmitOneShot();
        }
        finally
        {
            foreach (var (pool, set) in allocatedSets)
                _context.FreeDescriptorSet(pool, set);
            _dev.DestroyFramebuffer(_context.Device, framebuffer, null);
        }
    }

    private void RecordParallel(nint primary, int workers, VkGraphicsPipelineResource pipeline, ulong vkPipeline,
        VkViewport viewport, VkRect2D scissor, ulong[] descriptorSets, ulong renderPass, ulong framebuffer,
        int count, ulong indirectBuffer, ulong indirectOffset)
    {
        while (_recorders.Count < workers)
            _recorders.Add(new VulkanCommandLane(_context, secondary: true));
        // Each pool has one writer. Replay in slice order even when workers finish out of order.
        System.Threading.Tasks.Parallel.For(0, workers, i =>
        {
            int first = (int)((long)count * i / workers);
            int end = (int)((long)count * (i + 1) / workers);
            var lane = _recorders[i];
            lane.Begin(renderPass, framebuffer);
            RecordDraw(lane.Command, pipeline, vkPipeline, viewport, scissor, descriptorSets, true, true,
                end - first, 1, 0, 0, 0, indirectBuffer, indirectOffset + (ulong)first * IndirectStride, 0, 0, true);
            lane.End();
        });
        nint* commands = stackalloc nint[workers];
        for (int i = 0; i < workers; i++) commands[i] = _recorders[i].Command;
        _dev.CmdExecuteCommands(primary, (uint)workers, commands);
    }

    private void RecordDraw(nint cmd, VkGraphicsPipelineResource pipeline, ulong vkPipeline, VkViewport viewport,
        VkRect2D scissor, ulong[] descriptorSets, bool useVertexBuffer, bool indexed, int count, int instanceCount,
        int startIndex, int baseVertex, int startInstance, ulong indirectBuffer, ulong indirectOffset,
        ulong counter, ulong counterOffset, bool individual)
    {
            _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, vkPipeline);
            _dev.CmdSetViewport(cmd, 0, 1, &viewport);
            _dev.CmdSetScissor(cmd, 0, 1, &scissor);
            _dev.CmdSetStencilReference(cmd, VK_STENCIL_FACE_FRONT_AND_BACK, _activeRenderPass.StencilReference);
            _dev.CmdSetDepthBias(cmd, pipeline.Desc.State.OffsetUnits, 0f, pipeline.Desc.State.OffsetFactor);

            if (descriptorSets.Length > 0)
            {
                fixed (ulong* pSets = descriptorSets)
                {
                    _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline.PipelineLayout,
                        0, (uint)descriptorSets.Length, pSets, 0, null);
                }
            }

            if (useVertexBuffer && pipeline.VertexBindings.Length > 0)
            {
                int bindCount = Math.Max(_boundVertexStreamCount, pipeline.VertexBindings.Length);
                ulong* vbs = stackalloc ulong[bindCount];
                ulong* offsets = stackalloc ulong[bindCount];
                for (int i = 0; i < bindCount; i++)
                {
                    if (i < _boundVertexStreamCount && _boundVertexStreams[i].Buffer is { } streamBuf)
                    {
                        vbs[i] = streamBuf.Buffer;
                        offsets[i] = (ulong)Math.Max(0, _boundVertexStreams[i].Offset);
                    }
                    else
                    {
                        vbs[i] = _dummyBuffer;
                        offsets[i] = 0;
                    }
                }
                _dev.CmdBindVertexBuffers(cmd, 0, (uint)bindCount, vbs, offsets);
            }

            if (indexed)
            {
                uint indexType = _boundIndexBuffer!.Kind == PreviewBufferKind.Index16 ? VK_INDEX_TYPE_UINT16 : VK_INDEX_TYPE_UINT32;
                _dev.CmdBindIndexBuffer(cmd, _boundIndexBuffer.Buffer, (ulong)_boundIndexByteOffset, indexType);
                if (counter != 0)
                    _dev.CmdDrawIndexedIndirectCount(cmd, indirectBuffer, indirectOffset, counter, counterOffset, (uint)count, IndirectStride);
                else if (individual)
                {
                    for (int i = 0; i < count; i++)
                        _dev.CmdDrawIndexedIndirect(cmd, indirectBuffer, indirectOffset + (ulong)i * IndirectStride, 1, IndirectStride);
                }
                else if (indirectBuffer != 0)
                    _dev.CmdDrawIndexedIndirect(cmd, indirectBuffer, indirectOffset, (uint)count, IndirectStride);
                else
                    _dev.CmdDrawIndexed(cmd, (uint)count, checked((uint)instanceCount), (uint)startIndex, baseVertex, checked((uint)startInstance));
            }
            else
            {
                _dev.CmdDraw(cmd, (uint)count, checked((uint)instanceCount), 0, checked((uint)startInstance));
            }

    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => DispatchCore(groupsX, groupsY, groupsZ, false);

    public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ)
    {
        if (!_caps.AsyncCompute) throw new NotSupportedException("A second compute-capable queue is required.");
        DispatchCore(groupsX, groupsY, groupsZ, true);
    }

    public void WaitForCompute()
    {
        if (_pendingComputeSets == null) return;
        _computeLane!.Wait();
        foreach (var (pool, set) in _pendingComputeSets) _context.FreeDescriptorSet(pool, set);
        _pendingComputeSets = null;
    }

    private void DispatchCore(uint groupsX, uint groupsY, uint groupsZ, bool asynchronous)
    {
        WaitForCompute();
        var pipeline = _activeComputePipeline ?? throw new InvalidOperationException("No active compute pipeline for Dispatch.");
        if (groupsX == 0 || groupsY == 0 || groupsZ == 0)
        {
            return;
        }

        var allocatedSets = new List<(ulong Pool, ulong Set)>();
        var sampledTexturesToTransition = new List<VkTextureResource>();
        var storageTexturesToTransition = new List<VkTextureResource>();

        try
        {
            ulong[] descriptorSets = AllocateAndWriteDescriptorSets(
                pipeline.SetLayouts,
                pipeline.DescriptorSets,
                isCompute: true,
                allocatedSets,
                sampledTexturesToTransition,
                storageTexturesToTransition);

            void Record(nint cmd)
            {
                foreach (var st in sampledTexturesToTransition)
                {
                    uint targetLayout = st.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                    _context.TransitionImageLayout(cmd, st.Image, st.Format.AspectMask, st.CurrentLayout,
                        targetLayout, (uint)st.Desc.MipLevels, st.ArrayLayers);
                    st.CurrentLayout = targetLayout;
                }
                foreach (var st in storageTexturesToTransition)
                {
                    _context.TransitionImageLayout(cmd, st.Image, st.Format.AspectMask, st.CurrentLayout,
                        VK_IMAGE_LAYOUT_GENERAL, (uint)st.Desc.MipLevels, st.ArrayLayers);
                    st.CurrentLayout = VK_IMAGE_LAYOUT_GENERAL;
                }

                _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.Pipeline);
                if (descriptorSets.Length > 0)
                {
                    fixed (ulong* pSets = descriptorSets)
                    {
                        _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, pipeline.PipelineLayout,
                            0, (uint)descriptorSets.Length, pSets, 0, null);
                    }
                }

                _dev.CmdDispatch(cmd, groupsX, groupsY, groupsZ);

                var memBarrier = new VkMemoryBarrier
                {
                    SType = VK_STRUCTURE_TYPE_MEMORY_BARRIER,
                    SrcAccessMask = VK_ACCESS_SHADER_WRITE_BIT,
                    DstAccessMask = VK_ACCESS_SHADER_READ_BIT | VK_ACCESS_TRANSFER_READ_BIT | VK_ACCESS_HOST_READ_BIT |
                        VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_INDIRECT_COMMAND_READ_BIT
                };
                _dev.CmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
                    0, 1, &memBarrier, 0, null, 0, null);
            }
            if (asynchronous)
            {
                _computeLane ??= new VulkanCommandLane(_context, secondary: false);
                _computeLane.Begin();
                Record(_computeLane.Command);
                _computeLane.End();
                _computeLane.SubmitCompute();
                _pendingComputeSets = allocatedSets;
            }
            else _context.ExecuteOneShot(Record);
        }
        finally
        {
            if (_pendingComputeSets == null)
                foreach (var (pool, set) in allocatedSets) _context.FreeDescriptorSet(pool, set);
        }
    }

    // -------------------------------------------------------------------------
    // Copy, Resolve, Capability Checks & Top-Down ReadPixels
    // -------------------------------------------------------------------------

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        bool doResolve = resolveMultisample || (src.SampleCountBits > VK_SAMPLE_COUNT_1_BIT && dst.SampleCountBits == VK_SAMPLE_COUNT_1_BIT);

        if (doResolve && src.SampleCountBits > VK_SAMPLE_COUNT_1_BIT && dst.SampleCountBits == VK_SAMPLE_COUNT_1_BIT)
        {
            if (src.Format.VkFormat == dst.Format.VkFormat &&
                src.Desc.Width == dst.Desc.Width &&
                src.Desc.Height == dst.Desc.Height)
            {
                var resolve = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)src.Desc.Width, Height = (uint)src.Desc.Height, Depth = 1 }
                };

                nint cmd = _context.BeginOneShot();
                _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
                _context.TransitionImageLayout(cmd, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);
                _dev.CmdResolveImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve);
                _context.EndAndSubmitOneShot();
                src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                return;
            }

            // Format/size mismatch during MSAA resolve: resolve to temp 1x image of src format, then blit to dst.
            var tempDesc = new PreviewTextureDesc(src.Desc.Width, src.Desc.Height, src.Desc.Format, PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination);
            var temp = CreateTextureResourceInternal(tempDesc, default, default);
            try
            {
                var resolve = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)src.Desc.Width, Height = (uint)src.Desc.Height, Depth = 1 }
                };
                var blit = new VkImageBlit
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    SrcOffsets1 = new VkOffset3D { X = src.Desc.Width, Y = src.Desc.Height, Z = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstOffsets1 = new VkOffset3D { X = dst.Desc.Width, Y = dst.Desc.Height, Z = 1 }
                };

                nint cmd = _context.BeginOneShot();
                _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
                _context.TransitionImageLayout(cmd, temp.Image, temp.Format.AspectMask, temp.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
                _dev.CmdResolveImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    temp.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve);
                _context.TransitionImageLayout(cmd, temp.Image, temp.Format.AspectMask, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, 1, 1);
                _context.TransitionImageLayout(cmd, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);
                _dev.CmdBlitImage(cmd, temp.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
                _context.EndAndSubmitOneShot();
                src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            }
            finally
            {
                DestroyTextureResource(temp);
            }
            return;
        }

        CopyOrBlitImageRegion(src, 0, 0, dst, 0, 0, Math.Min(src.ArrayLayers, dst.ArrayLayers));
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = GetTexture(source);
        var dst = GetTexture(destination);
        CopyOrBlitImageRegion(src, (uint)sourceMip, (uint)sourceSlice, dst, (uint)destinationMip, (uint)destinationSlice, 1u);
    }

    private void CopyOrBlitImageRegion(
        VkTextureResource src,
        uint srcMip,
        uint srcSlice,
        VkTextureResource dst,
        uint dstMip,
        uint dstSlice,
        uint layerCount)
    {
        int srcW = Math.Max(1, src.Desc.Width >> (int)srcMip);
        int srcH = Math.Max(1, src.Desc.Height >> (int)srcMip);
        int dstW = Math.Max(1, dst.Desc.Width >> (int)dstMip);
        int dstH = Math.Max(1, dst.Desc.Height >> (int)dstMip);

        bool canCopy = src.Format.VkFormat == dst.Format.VkFormat &&
                       srcW == dstW && srcH == dstH &&
                       src.SampleCountBits == dst.SampleCountBits;

        _context.ExecuteOneShot(cmd =>
        {
            _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
            _context.TransitionImageLayout(cmd, dst.Image, dst.Format.AspectMask, dst.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, (uint)dst.Desc.MipLevels, dst.ArrayLayers);

            if (canCopy)
            {
                var copy = new VkImageCopy
                {
                    SrcSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = src.Format.AspectMask,
                        MipLevel = srcMip,
                        BaseArrayLayer = srcSlice,
                        LayerCount = layerCount
                    },
                    DstSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = dst.Format.AspectMask,
                        MipLevel = dstMip,
                        BaseArrayLayer = dstSlice,
                        LayerCount = layerCount
                    },
                    Extent = new VkExtent3D { Width = (uint)srcW, Height = (uint)srcH, Depth = 1 }
                };
                _dev.CmdCopyImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
            }
            else
            {
                var blit = new VkImageBlit
                {
                    SrcSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = src.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = srcMip,
                        BaseArrayLayer = srcSlice,
                        LayerCount = layerCount
                    },
                    SrcOffsets1 = new VkOffset3D { X = srcW, Y = srcH, Z = 1 },
                    DstSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = dst.Format.IsDepth ? VK_IMAGE_ASPECT_DEPTH_BIT : VK_IMAGE_ASPECT_COLOR_BIT,
                        MipLevel = dstMip,
                        BaseArrayLayer = dstSlice,
                        LayerCount = layerCount
                    },
                    DstOffsets1 = new VkOffset3D { X = dstW, Y = dstH, Z = 1 }
                };
                _dev.CmdBlitImage(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    dst.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
            }
        });

        src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
        dst.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    }

    public void RequireMultisampling(PreviewTextureFormat format, int sampleCount)
    {
        if (sampleCount <= 1)
        {
            return;
        }
        if (sampleCount > _caps.MaxMsaaSamples)
        {
            throw new NotSupportedException(
                $"Vulkan device supports at most {_caps.MaxMsaaSamples} MSAA samples (requested {sampleCount} for {format}).");
        }
    }

    public void RequireVertexRenderTargetArrayIndex()
    {
        // Supported natively in Vulkan 1.1+ via SPIR-V Layer output / multiview or GS passthrough.
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        var tex = GetTexture(source);
        int outputBytes = checked(width * height * 4);
        if (width <= 0 || height <= 0 || width > tex.Desc.Width || height > tex.Desc.Height)
            throw new ArgumentOutOfRangeException(nameof(width), "Readback exceeds the source image.");

        VkTextureResource readSource = tex;
        VkTextureResource? tempResolved = null;
        VkTextureResource? tempBlit = null;

        try
        {
            if (tex.SampleCountBits > VK_SAMPLE_COUNT_1_BIT)
            {
                tempResolved = CreateTextureResourceInternal(
                    new PreviewTextureDesc(tex.Desc.Width, tex.Desc.Height, tex.Desc.Format, PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination),
                    default,
                    default);
                var resolve = new VkImageResolve
                {
                    SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                    Extent = new VkExtent3D { Width = (uint)tex.Desc.Width, Height = (uint)tex.Desc.Height, Depth = 1 }
                };
                nint cmdResolve = _context.BeginOneShot();
                _context.TransitionImageLayout(cmdResolve, tex.Image, tex.Format.AspectMask, tex.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)tex.Desc.MipLevels, tex.ArrayLayers);
                _context.TransitionImageLayout(cmdResolve, tempResolved.Image, tempResolved.Format.AspectMask, tempResolved.CurrentLayout,
                    VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
                _dev.CmdResolveImage(cmdResolve, tex.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                    tempResolved.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &resolve);
                _context.EndAndSubmitOneShot();
                tex.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
                tempResolved.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
                readSource = tempResolved;
            }

            if (format == PreviewTextureFormat.Rgba8Unorm && readSource.Desc.Format == PreviewTextureFormat.A8Unorm)
            {
                // Preserve A8Unorm swizzle semantics (0, 0, 0, R) on direct CPU readback.
                var result = new byte[outputBytes];
                byte[] r8 = CopyImageToStagingBytes(readSource, width, height, 1, VK_IMAGE_ASPECT_COLOR_BIT);
                for (int i = 0; i < r8.Length; i++)
                {
                    result[i * 4 + 3] = r8[i];
                }
                return result;
            }

            if (format == PreviewTextureFormat.Depth32Float || readSource.Format.IsDepth)
            {
                if (readSource.Format.VkFormat == VK_FORMAT_D24_UNORM_S8_UINT)
                {
                    var result = new byte[outputBytes];
                    byte[] raw = CopyImageToStagingBytes(readSource, width, height, 4, VK_IMAGE_ASPECT_DEPTH_BIT);
                    var srcU32 = MemoryMarshal.Cast<byte, uint>(raw);
                    var dstF32 = MemoryMarshal.Cast<byte, float>(result.AsSpan());
                    for (int i = 0; i < dstF32.Length; i++)
                    {
                        dstF32[i] = (srcU32[i] & 0x00FFFFFFu) / 16777215.0f;
                    }
                    return result;
                }

                return CopyImageToStagingBytes(readSource, width, height, 4, VK_IMAGE_ASPECT_DEPTH_BIT);
            }

            if (format == PreviewTextureFormat.R32Float && readSource.Format.VkFormat == VK_FORMAT_R32_SFLOAT)
            {
                return CopyImageToStagingBytes(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT);
            }

            if (format == PreviewTextureFormat.Rgba8Unorm && readSource.Format.VkFormat == VK_FORMAT_R8G8B8A8_UNORM)
            {
                return CopyImageToStagingBytes(readSource, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT);
            }

            // General color conversion via vkCmdBlitImage to temporary VK_FORMAT_R8G8B8A8_UNORM image
            tempBlit = CreateTextureResourceInternal(
                new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination),
                default,
                default);
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                SrcOffsets1 = new VkOffset3D { X = Math.Min(width, readSource.Desc.Width), Y = Math.Min(height, readSource.Desc.Height), Z = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = VK_IMAGE_ASPECT_COLOR_BIT, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
                DstOffsets1 = new VkOffset3D { X = width, Y = height, Z = 1 }
            };
            nint cmdBlit = _context.BeginOneShot();
            _context.TransitionImageLayout(cmdBlit, readSource.Image, readSource.Format.AspectMask, readSource.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)readSource.Desc.MipLevels, readSource.ArrayLayers);
            _context.TransitionImageLayout(cmdBlit, tempBlit.Image, VK_IMAGE_ASPECT_COLOR_BIT, tempBlit.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, 1);
            _dev.CmdBlitImage(cmdBlit, readSource.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                tempBlit.Image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &blit, VK_FILTER_NEAREST);
            _context.EndAndSubmitOneShot();
            readSource.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
            tempBlit.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;

            return CopyImageToStagingBytes(tempBlit, width, height, 4, VK_IMAGE_ASPECT_COLOR_BIT);
        }
        finally
        {
            if (tempBlit != null) DestroyTextureResource(tempBlit);
            if (tempResolved != null) DestroyTextureResource(tempResolved);
        }
    }

    private byte[] CopyImageToStagingBytes(VkTextureResource src, int width, int height, int bytesPerPixel, uint aspectMask)
    {
        int byteCount = checked(width * height * bytesPerPixel);
        if (_readbackCapacity < byteCount)
        {
            _context.CreateBuffer((ulong)byteCount, VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
                out ulong buffer, out ulong memory, preferredMemoryProperties: VK_MEMORY_PROPERTY_HOST_CACHED_BIT);
            ReleaseReadback();
            _readbackBuffer = buffer;
            _readbackMemory = memory;
            _readbackCapacity = byteCount;
        }
        // One-shot submissions complete before the host reads or reuses this buffer.
        {
            var region = new VkBufferImageCopy
            {
                BufferOffset = 0,
                BufferRowLength = 0,
                BufferImageHeight = 0,
                ImageSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = aspectMask,
                    MipLevel = 0,
                    BaseArrayLayer = 0,
                    LayerCount = 1
                },
                ImageExtent = new VkExtent3D { Width = (uint)width, Height = (uint)height, Depth = 1 }
            };

            nint cmd = _context.BeginOneShot();
            _context.TransitionImageLayout(cmd, src.Image, src.Format.AspectMask, src.CurrentLayout,
                VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, (uint)src.Desc.MipLevels, src.ArrayLayers);
            _dev.CmdCopyImageToBuffer(cmd, src.Image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, _readbackBuffer, 1, &region);
            _context.EndAndSubmitOneShot();
            src.CurrentLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;

            var bytes = new byte[byteCount];
            _context.ReadHostMemory(_readbackMemory, bytes);
            return bytes;
        }
    }

    private void ReleaseReadback()
    {
        if (_readbackBuffer != 0) _dev.DestroyBuffer(_context.Device, _readbackBuffer, null);
        if (_readbackMemory != 0) _dev.FreeMemory(_context.Device, _readbackMemory, null);
        _readbackBuffer = _readbackMemory = 0;
        _readbackCapacity = 0;
    }

    // -------------------------------------------------------------------------
    // RenderPass, Graphics Pipeline & Descriptor Set Construction
    // -------------------------------------------------------------------------

    private ulong GetOrCreateRenderPass(RenderPassKey key)
    {
        if (_renderPasses.TryGetValue(key, out ulong existing))
        {
            return existing;
        }

        int colorCount = key.ColorFormats.Length;
        bool hasDepth = key.DepthFormat != VK_FORMAT_UNDEFINED;
        int totalAttachments = colorCount + (hasDepth ? 1 : 0);

        VkAttachmentDescription* attachments = stackalloc VkAttachmentDescription[Math.Max(1, totalAttachments)];
        VkAttachmentReference* colorRefs = stackalloc VkAttachmentReference[Math.Max(1, colorCount)];

        for (int i = 0; i < colorCount; i++)
        {
            attachments[i] = new VkAttachmentDescription
            {
                Format = key.ColorFormats[i],
                Samples = key.SampleBits,
                LoadOp = key.ClearColorOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                StencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                StencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                InitialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                FinalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
            };
            colorRefs[i] = new VkAttachmentReference
            {
                Attachment = (uint)i,
                Layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL
            };
        }

        VkAttachmentReference depthRef = default;
        if (hasDepth)
        {
            attachments[colorCount] = new VkAttachmentDescription
            {
                Format = key.DepthFormat,
                Samples = key.SampleBits,
                LoadOp = key.ClearDepthOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                StencilLoadOp = key.ClearDepthOnLoad ? VK_ATTACHMENT_LOAD_OP_CLEAR : VK_ATTACHMENT_LOAD_OP_LOAD,
                StencilStoreOp = VK_ATTACHMENT_STORE_OP_STORE,
                InitialLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
                FinalLayout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            };
            depthRef = new VkAttachmentReference
            {
                Attachment = (uint)colorCount,
                Layout = VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            };
        }

        var subpass = new VkSubpassDescription
        {
            PipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS,
            ColorAttachmentCount = (uint)colorCount,
            PColorAttachments = colorCount > 0 ? colorRefs : null,
            PDepthStencilAttachment = hasDepth ? &depthRef : null
        };

        var dependency = new VkSubpassDependency
        {
            SrcSubpass = VK_SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
            DstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
            SrcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            DstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT |
                            VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT
        };

        var rpInfo = new VkRenderPassCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
            AttachmentCount = (uint)totalAttachments,
            PAttachments = totalAttachments > 0 ? attachments : null,
            SubpassCount = 1,
            PSubpasses = &subpass,
            DependencyCount = 1,
            PDependencies = &dependency
        };

        ulong rp = 0;
        CheckResult(_dev.CreateRenderPass(_context.Device, &rpInfo, null, &rp), "vkCreateRenderPass");
        _renderPasses[key] = rp;
        return rp;
    }

    private ulong CreateTemporaryFramebuffer(ulong renderPass, ReadOnlySpan<ulong> attachments, uint width, uint height, uint layers)
    {
        fixed (ulong* pAtt = attachments)
        {
            var fbInfo = new VkFramebufferCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                RenderPass = renderPass,
                AttachmentCount = (uint)attachments.Length,
                PAttachments = attachments.Length > 0 ? pAtt : null,
                Width = width,
                Height = height,
                Layers = Math.Max(1u, layers)
            };
            ulong fb = 0;
            CheckResult(_dev.CreateFramebuffer(_context.Device, &fbInfo, null, &fb), "vkCreateFramebuffer");
            return fb;
        }
    }

    private ulong GetOrCreateCompiledGraphicsPipeline(
        VkGraphicsPipelineResource pipeline,
        RenderPassKey rpKey,
        ulong renderPass,
        PreviewPrimitiveTopology topology,
        bool hasDepth,
        bool hasStencil)
    {
        var variantKey = new GraphicsPipelineVariantKey(rpKey, topology);
        if (pipeline.CompiledVariants.TryGetValue(variantKey, out ulong existing))
        {
            return existing;
        }

        var stringAllocs = new List<nint>(pipeline.Stages.Count);
        try
        {
            var stageInfos = new VkPipelineShaderStageCreateInfo[pipeline.Stages.Count];
            for (int i = 0; i < pipeline.Stages.Count; i++)
            {
                var st = pipeline.Stages[i];
                stageInfos[i] = new VkPipelineShaderStageCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                    Stage = st.VkStageBit,
                    Module = st.Module,
                    PName = AllocAsciiString(st.EntryPoint, stringAllocs)
                };
            }

            bool hasVertexInputs = pipeline.VertexAttributes.Length > 0 && pipeline.VertexBindings.Length > 0;

            var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                Topology = MapTopology(topology),
                PrimitiveRestartEnable = VK_FALSE
            };

            bool hasTess = pipeline.Stages.Any(s => s.ProgramKind is ShaderPreviewProgramKind.Hull or ShaderPreviewProgramKind.Domain);
            var tessState = new VkPipelineTessellationStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_TESSELLATION_STATE_CREATE_INFO,
                PatchControlPoints = (uint)pipeline.PatchControlPoints
            };

            var viewportState = new VkPipelineViewportStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                ViewportCount = 1,
                ScissorCount = 1
            };

            var state = pipeline.Desc.State;
            var rasterState = new VkPipelineRasterizationStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                DepthClampEnable = (!state.ZClip && _caps.SupportsDepthClamp) ? VK_TRUE : VK_FALSE,
                RasterizerDiscardEnable = VK_FALSE,
                PolygonMode = VK_POLYGON_MODE_FILL,
                CullMode = state.Cull switch
                {
                    ShaderPreviewCull.Off => VK_CULL_MODE_NONE,
                    ShaderPreviewCull.Front => VK_CULL_MODE_FRONT_BIT,
                    _ => VK_CULL_MODE_BACK_BIT
                },
                FrontFace = pipeline.Desc.FrontCounterClockwise
                    ? VK_FRONT_FACE_COUNTER_CLOCKWISE
                    : VK_FRONT_FACE_CLOCKWISE,
                DepthBiasEnable = (state.OffsetFactor != 0f || state.OffsetUnits != 0) ? VK_TRUE : VK_FALSE,
                DepthBiasConstantFactor = state.OffsetUnits,
                DepthBiasSlopeFactor = state.OffsetFactor,
                LineWidth = 1f
            };

            var multisampleState = new VkPipelineMultisampleStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                RasterizationSamples = rpKey.SampleBits,
                AlphaToCoverageEnable = state.AlphaToMask ? VK_TRUE : VK_FALSE
            };

            bool depthEnabled = hasDepth && (state.ZWrite || state.ZTest != ShaderPreviewDepth.Off);
            bool stencilEnabled = hasDepth && hasStencil && state.Stencil != null;
            var depthStencil = new VkPipelineDepthStencilStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO,
                DepthTestEnable = depthEnabled ? VK_TRUE : VK_FALSE,
                DepthWriteEnable = (hasDepth && state.ZWrite) ? VK_TRUE : VK_FALSE,
                DepthCompareOp = MapCompareOp(state.ZTest),
                StencilTestEnable = stencilEnabled ? VK_TRUE : VK_FALSE,
                Front = stencilEnabled ? MapStencilFace(state.Stencil!.Front, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference) : default,
                Back = stencilEnabled ? MapStencilFace(state.Stencil!.Back, state.Stencil.ReadMask, state.Stencil.WriteMask, state.Stencil.Reference) : default,
                MinDepthBounds = 0f,
                MaxDepthBounds = 1f
            };

            int colorCount = rpKey.ColorFormats.Length;
            VkPipelineColorBlendAttachmentState* blendAttachments = stackalloc VkPipelineColorBlendAttachmentState[Math.Max(1, colorCount)];
            var perRtBlends = pipeline.Desc.ColorTargetBlends;
            for (int i = 0; i < colorCount; i++)
            {
                if (!_caps.SupportsIndependentBlend && i > 0)
                {
                    blendAttachments[i] = blendAttachments[0];
                }
                else if (perRtBlends != null && i < perRtBlends.Count)
                {
                    var rt = perRtBlends[i];
                    blendAttachments[i] = BuildBlendAttachment(rt.Blend, rt.Source, rt.Destination, rt.SourceAlpha, rt.DestinationAlpha,
                        rt.Operation, rt.AlphaOperation, rt.ColorMask);
                }
                else
                {
                    blendAttachments[i] = BuildBlendAttachment(state.Blend, state.Source, state.Destination, state.SourceAlpha,
                        state.DestinationAlpha, state.Operation, state.AlphaOperation, state.ColorMask);
                }
            }

            var blendState = new VkPipelineColorBlendStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO,
                LogicOpEnable = VK_FALSE,
                AttachmentCount = (uint)colorCount,
                PAttachments = colorCount > 0 ? blendAttachments : null
            };

            uint* dynamicStates = stackalloc uint[]
            {
                VK_DYNAMIC_STATE_VIEWPORT,
                VK_DYNAMIC_STATE_SCISSOR,
                VK_DYNAMIC_STATE_DEPTH_BIAS,
                VK_DYNAMIC_STATE_STENCIL_REFERENCE
            };
            var dynamicState = new VkPipelineDynamicStateCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                DynamicStateCount = 4,
                PDynamicStates = dynamicStates
            };

            fixed (VkPipelineShaderStageCreateInfo* pStages = stageInfos)
            fixed (VkVertexInputBindingDescription* pBindings = pipeline.VertexBindings)
            fixed (VkVertexInputAttributeDescription* pAttrs = pipeline.VertexAttributes)
            {
                var vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO,
                    VertexBindingDescriptionCount = hasVertexInputs ? (uint)pipeline.VertexBindings.Length : 0u,
                    PVertexBindingDescriptions = hasVertexInputs ? pBindings : null,
                    VertexAttributeDescriptionCount = hasVertexInputs ? (uint)pipeline.VertexAttributes.Length : 0u,
                    PVertexAttributeDescriptions = hasVertexInputs ? pAttrs : null
                };

                var gpInfo = new VkGraphicsPipelineCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                    StageCount = (uint)stageInfos.Length,
                    PStages = pStages,
                    PVertexInputState = &vertexInput,
                    PInputAssemblyState = &inputAssembly,
                    PTessellationState = hasTess ? &tessState : null,
                    PViewportState = &viewportState,
                    PRasterizationState = &rasterState,
                    PMultisampleState = &multisampleState,
                    PDepthStencilState = &depthStencil,
                    PColorBlendState = &blendState,
                    PDynamicState = &dynamicState,
                    Layout = pipeline.PipelineLayout,
                    RenderPass = renderPass,
                    Subpass = 0,
                    BasePipelineIndex = -1
                };

                ulong vkPipe = 0;
                CheckResult(_dev.CreateGraphicsPipelines(_context.Device, _context.PipelineCache, 1, &gpInfo, null, &vkPipe),
                    "vkCreateGraphicsPipelines");
                pipeline.CompiledVariants[variantKey] = vkPipe;
                return vkPipe;
            }
        }
        finally
        {
            foreach (nint mem in stringAllocs) Marshal.FreeHGlobal(mem);
        }
    }

    private (ulong[] SetLayouts, ulong PipelineLayout) CreateDescriptorAndPipelineLayouts(
        IReadOnlyList<MergedDescriptorSet> sets)
    {
        if (sets.Count == 0)
        {
            var emptyLayoutInfo = new VkPipelineLayoutCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO
            };
            ulong emptyPipelineLayout = 0;
            CheckResult(_dev.CreatePipelineLayout(_context.Device, &emptyLayoutInfo, null, &emptyPipelineLayout), "vkCreatePipelineLayout(Empty)");
            return ([], emptyPipelineLayout);
        }

        int maxSet = sets.Max(s => s.SetIndex);
        if (maxSet < 0 || maxSet >= _limits.MaxBoundDescriptorSets)
        {
            throw new InvalidDataException($"SPIR-V descriptor set {maxSet} exceeds maxBoundDescriptorSets ({_limits.MaxBoundDescriptorSets}).");
        }
        int images = 0, samplers = 0;
        foreach (var set in sets)
        {
            foreach (var binding in set.Bindings)
            {
                if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                    images += binding.DescriptorCount;
                if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                    samplers += binding.DescriptorCount;
                if (!binding.IsRuntimeArray) continue;
                foreach (var other in set.Bindings)
                {
                    if (other == binding || other.Binding >= binding.Binding + binding.DescriptorCount ||
                        binding.Binding >= other.Binding + other.DescriptorCount) continue;
                    if (other.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER ||
                        binding.DescriptorType == VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER && other.DescriptorType == VK_DESCRIPTOR_TYPE_SAMPLER)
                        throw new InvalidDataException($"Runtime descriptor slots overlap at set {set.SetIndex}, binding {binding.Binding}.");
                }
            }
        }
        if (images > _limits.MaxDescriptorSetSampledImages || samplers > _limits.MaxDescriptorSetSamplers)
            throw new NotSupportedException("Pipeline exceeds Vulkan sampled image or sampler limits.");
        var setLayouts = new ulong[maxSet + 1];
        var setByIndex = sets.ToDictionary(s => s.SetIndex);

        try
        {
            for (int setIdx = 0; setIdx <= maxSet; setIdx++)
            {
                if (setByIndex.TryGetValue(setIdx, out var mergedSet) && mergedSet.Bindings.Length > 0)
                {
                    var vkBindings = new VkDescriptorSetLayoutBinding[mergedSet.Bindings.Length];
                    for (int i = 0; i < mergedSet.Bindings.Length; i++)
                    {
                        var b = mergedSet.Bindings[i];
                        vkBindings[i] = new VkDescriptorSetLayoutBinding
                        {
                            Binding = (uint)b.Binding,
                            DescriptorType = b.DescriptorType,
                            DescriptorCount = (uint)Math.Max(1, b.DescriptorCount),
                            StageFlags = b.StageFlags
                        };
                    }
                    fixed (VkDescriptorSetLayoutBinding* pB = vkBindings)
                    {
                        var dslInfo = new VkDescriptorSetLayoutCreateInfo
                        {
                            SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                            BindingCount = (uint)vkBindings.Length,
                            PBindings = pB
                        };
                        ulong dsl = 0;
                        CheckResult(_dev.CreateDescriptorSetLayout(_context.Device, &dslInfo, null, &dsl), "vkCreateDescriptorSetLayout");
                        setLayouts[setIdx] = dsl;
                    }
                }
                else
                {
                    var emptyDsl = new VkDescriptorSetLayoutCreateInfo
                    {
                        SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO
                    };
                    ulong dsl = 0;
                    CheckResult(_dev.CreateDescriptorSetLayout(_context.Device, &emptyDsl, null, &dsl), "vkCreateDescriptorSetLayout(Empty)");
                    setLayouts[setIdx] = dsl;
                }
            }

            fixed (ulong* pSetLayouts = setLayouts)
            {
                var plInfo = new VkPipelineLayoutCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                    SetLayoutCount = (uint)setLayouts.Length,
                    PSetLayouts = pSetLayouts
                };
                ulong pl = 0;
                CheckResult(_dev.CreatePipelineLayout(_context.Device, &plInfo, null, &pl), "vkCreatePipelineLayout");
                return (setLayouts, pl);
            }
        }
        catch
        {
            foreach (ulong dsl in setLayouts)
            {
                if (dsl != 0) _dev.DestroyDescriptorSetLayout(_context.Device, dsl, null);
            }
            throw;
        }
    }

    private ulong[] AllocateAndWriteDescriptorSets(
        ulong[] setLayouts,
        IReadOnlyList<MergedDescriptorSet> mergedSets,
        bool isCompute,
        List<(ulong Pool, ulong Set)> allocatedSets,
        List<VkTextureResource> sampledTextures,
        List<VkTextureResource> storageTextures)
    {
        if (setLayouts.Length == 0)
        {
            return [];
        }

        var sets = new ulong[setLayouts.Length];
        var mergedBySet = mergedSets.ToDictionary(s => s.SetIndex);

        for (int setIdx = 0; setIdx < setLayouts.Length; setIdx++)
        {
            var (pool, set) = _context.AllocateDescriptorSet(setLayouts[setIdx]);
            allocatedSets.Add((pool, set));
            sets[setIdx] = set;

            if (!mergedBySet.TryGetValue(setIdx, out var mergedSet) || mergedSet.Bindings.Length == 0)
            {
                continue;
            }

            int totalEntries = mergedSet.Bindings.Sum(b => Math.Max(1, b.DescriptorCount));
            var bufferInfos = new VkDescriptorBufferInfo[totalEntries];
            var imageInfos = new VkDescriptorImageInfo[totalEntries];
            var writes = new VkWriteDescriptorSet[mergedSet.Bindings.Length];
            int bufCursor = 0;
            int imgCursor = 0;

            fixed (VkDescriptorBufferInfo* pBufInfos = bufferInfos)
            fixed (VkDescriptorImageInfo* pImgInfos = imageInfos)
            {
                for (int i = 0; i < mergedSet.Bindings.Length; i++)
                {
                    var binding = mergedSet.Bindings[i];
                    int count = Math.Max(1, binding.DescriptorCount);
                    var write = new VkWriteDescriptorSet
                    {
                        SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                        DstSet = set,
                        DstBinding = (uint)binding.Binding,
                        DstArrayElement = 0,
                        DescriptorCount = (uint)count,
                        DescriptorType = binding.DescriptorType
                    };

                    switch (binding.DescriptorType)
                    {
                        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveUniformBuffer(binding, arr, out ulong buf, out ulong offset, out ulong range);
                                bufferInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = offset, Range = range };
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:
                        {
                            int start = bufCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ResolveStorageBuffer(binding, arr, isCompute, out ulong buf, out ulong range);
                                bufferInfos[bufCursor++] = new VkDescriptorBufferInfo { Buffer = buf, Offset = 0, Range = range };
                            }
                            write.PBufferInfo = pBufInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLER:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                ulong sampler = ResolveSampler(binding, arr);
                                imageInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler };
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveSampledTexture(binding, arr);
                                sampledTextures.Add(tex);
                                uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                                imageInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = tex.SampledView, ImageLayout = layout };
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveSampledTexture(binding, arr);
                                ulong sampler = ResolveSamplerForCombined(binding, arr);
                                sampledTextures.Add(tex);
                                uint layout = tex.Format.IsDepth ? VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL : VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
                                imageInfos[imgCursor++] = new VkDescriptorImageInfo { Sampler = sampler, ImageView = tex.SampledView, ImageLayout = layout };
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                        case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:
                        {
                            int start = imgCursor;
                            for (int arr = 0; arr < count; arr++)
                            {
                                var tex = ResolveStorageTexture(binding, arr, isCompute);
                                storageTextures.Add(tex);
                                imageInfos[imgCursor++] = new VkDescriptorImageInfo { ImageView = tex.AttachmentView, ImageLayout = VK_IMAGE_LAYOUT_GENERAL };
                            }
                            write.PImageInfo = pImgInfos + start;
                            break;
                        }
                    }

                    writes[i] = write;
                }

                fixed (VkWriteDescriptorSet* pWrites = writes)
                {
                    _dev.UpdateDescriptorSets(_context.Device, (uint)writes.Length, pWrites, 0, null);
                }
            }
        }

        return sets;
    }

    internal static int PackDescriptorSlot(int descriptorSet, int binding) =>
        descriptorSet > 0 ? (descriptorSet << 16) | (binding & 0xFFFF) : binding;

    private static bool TryFindStageBinding<THandle>(
        Dictionary<(ShaderPreviewProgramKind Stage, int Slot), THandle> table,
        ShaderPreviewProgramKind[] stages,
        int descriptorSet,
        int bindingSlot,
        Func<THandle, bool> isValid,
        out THandle found)
    {
        int packed = PackDescriptorSlot(descriptorSet, bindingSlot);
        if (packed != bindingSlot)
        {
            foreach (var stage in stages)
            {
                if (table.TryGetValue((stage, packed), out var h) && isValid(h))
                {
                    found = h;
                    return true;
                }
            }
            foreach (var ((_, s), h) in table)
            {
                if (s == packed && isValid(h))
                {
                    found = h;
                    return true;
                }
            }
        }

        foreach (var stage in stages)
        {
            if (table.TryGetValue((stage, bindingSlot), out var h) && isValid(h))
            {
                found = h;
                return true;
            }
        }
        foreach (var ((_, s), h) in table)
        {
            if (s == bindingSlot && isValid(h))
            {
                found = h;
                return true;
            }
        }

        found = default!;
        return false;
    }

    private void ResolveUniformBuffer(MergedDescriptorBinding binding, int arrayIndex, out ulong buffer, out ulong offset, out ulong range)
    {
        int slot = binding.SourceSlot + arrayIndex;
        BoundConstantBuffer bound = default;
        if (binding.Strict) bound = RequireBinding(_boundConstantBuffers, binding, slot);
        if (binding.Strict || TryFindStageBinding(_boundConstantBuffers, binding.Stages, binding.Set, slot, static b => b.Handle.IsValid, out bound))
        {
            var res = GetBuffer(bound.Handle);
            buffer = res.Buffer;
            offset = (ulong)Math.Max(0, bound.ByteOffset);
            int remaining = Math.Max(0, res.ByteSize - bound.ByteOffset);
            range = bound.ByteSize > 0
                ? (ulong)Math.Min(bound.ByteSize, remaining)
                : (ulong)remaining;
            return;
        }
        buffer = _dummyBuffer;
        offset = 0;
        range = DummyBufferBytes;
    }

    private void ResolveStorageBuffer(MergedDescriptorBinding binding, int arrayIndex, bool isCompute, out ulong buffer, out ulong range)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int packed = PackDescriptorSlot(binding.Set, slot);
        if (binding.Strict)
        {
            if (isCompute && _boundComputeOutputBuffers.TryGetValue(packed, out var output))
            {
                var compute = GetComputeBuffer(output);
                buffer = compute.Buffer;
                range = (ulong)compute.ByteSize;
            }
            else ResolveStructuredVkBuffer(RequireBinding(_boundStructuredBuffers, binding, slot), out buffer, out range);
            return;
        }
        if (isCompute &&
            ((packed != slot && _boundComputeOutputBuffers.TryGetValue(packed, out var packedOut) && packedOut.IsValid) ||
             (_boundComputeOutputBuffers.TryGetValue(slot, out packedOut) && packedOut.IsValid)))
        {
            var cb = GetComputeBuffer(packedOut);
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }

        if (TryFindStageBinding(_boundStructuredBuffers, binding.Stages, binding.Set, slot,
                static s => s.Buffer.IsValid || s.ComputeBuffer.IsValid || s.AppendBuffer.IsValid, out var src))
        {
            ResolveStructuredVkBuffer(src, out buffer, out range);
            return;
        }

        if ((packed != slot && _boundComputeOutputBuffers.TryGetValue(packed, out var fallbackOut) && fallbackOut.IsValid) ||
            (_boundComputeOutputBuffers.TryGetValue(slot, out fallbackOut) && fallbackOut.IsValid))
        {
            var cb = GetComputeBuffer(fallbackOut);
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }

        if (!isCompute && _activeRenderPass.AppendTarget.IsValid)
        {
            var append = GetAppendBuffer(_activeRenderPass.AppendTarget);
            buffer = append.DataBuffer;
            range = (ulong)(append.Capacity * append.ElementStride);
            return;
        }

        buffer = _dummyBuffer;
        range = DummyBufferBytes;
    }

    private void ResolveStructuredVkBuffer(BoundStructuredSource src, out ulong buffer, out ulong range)
    {
        if (src.Buffer.IsValid)
        {
            var b = GetBuffer(src.Buffer);
            buffer = b.Buffer;
            range = (ulong)b.ByteSize;
            return;
        }
        if (src.ComputeBuffer.IsValid)
        {
            var cb = GetComputeBuffer(src.ComputeBuffer);
            buffer = cb.Buffer;
            range = (ulong)cb.ByteSize;
            return;
        }
        var ab = GetAppendBuffer(src.AppendBuffer);
        buffer = ab.DataBuffer;
        range = (ulong)(ab.Capacity * ab.ElementStride);
    }

    private static T RequireBinding<T>(Dictionary<(ShaderPreviewProgramKind Stage, int Slot), T> table,
        MergedDescriptorBinding binding, int slot) where T : struct
    {
        int packed = PackDescriptorSlot(binding.Set, slot);
        T? result = null;
        foreach (var stage in binding.Stages)
        {
            if (!table.TryGetValue((stage, packed), out var value)) continue;
            if (result.HasValue && !EqualityComparer<T>.Default.Equals(result.Value, value))
                throw new InvalidOperationException($"Conflicting resources at set {binding.Set}, slot {slot}.");
            result = value;
        }
        return result ?? throw new InvalidOperationException($"Missing {typeof(T).Name} at set {binding.Set}, slot {slot}.");
    }

    private VkTextureResource ResolveSampledTexture(MergedDescriptorBinding binding, int arrayIndex)
    {
        int slot = binding.SourceSlot + arrayIndex;
        if (binding.Strict)
            return GetTexture(RequireBinding(_boundTextures, binding, slot));
        if (TryFindStageBinding(_boundTextures, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle))
        {
            return GetTexture(handle);
        }
        return _dummyTextures.TryGetValue(binding.TextureDimension, out var dummy)
            ? dummy
            : _dummyTextures[ShaderPreviewTextureDimension.Texture2D];
    }

    private ulong ResolveSampler(MergedDescriptorBinding binding, int arrayIndex)
    {
        int slot = binding.SourceSlot + arrayIndex;
        if (binding.Strict)
            return GetSampler(RequireBinding(_boundSamplers, binding, slot)).Sampler;
        if (TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle))
        {
            return GetSampler(handle).Sampler;
        }
        return _defaultSampler;
    }

    private ulong ResolveSamplerForCombined(MergedDescriptorBinding binding, int arrayIndex)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int explicitSamplerSlot = binding.AssociatedSamplerSlot >= 0 ? binding.AssociatedSamplerSlot + arrayIndex : slot;
        if (binding.Strict)
            return GetSampler(RequireBinding(_boundSamplers, binding, explicitSamplerSlot)).Sampler;

        if (TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, explicitSamplerSlot, static h => h.IsValid, out var handle))
        {
            return GetSampler(handle).Sampler;
        }
        if (explicitSamplerSlot != slot &&
            TryFindStageBinding(_boundSamplers, binding.Stages, binding.Set, slot, static h => h.IsValid, out var slotHandle))
        {
            return GetSampler(slotHandle).Sampler;
        }
        return _defaultSampler;
    }

    private VkTextureResource ResolveStorageTexture(MergedDescriptorBinding binding, int arrayIndex, bool isCompute)
    {
        int slot = binding.SourceSlot + arrayIndex;
        int packed = PackDescriptorSlot(binding.Set, slot);
        if (binding.Strict)
            return GetTexture(isCompute ? _boundComputeOutputTextures[packed] : RequireBinding(_boundTextures, binding, slot));
        if ((packed != slot && _boundComputeOutputTextures.TryGetValue(packed, out var outHandle) && outHandle.IsValid) ||
            (_boundComputeOutputTextures.TryGetValue(slot, out outHandle) && outHandle.IsValid))
        {
            return GetTexture(outHandle);
        }
        if (!isCompute && TryFindStageBinding(_boundTextures, binding.Stages, binding.Set, slot, static h => h.IsValid, out var handle))
        {
            return GetTexture(handle);
        }
        return _dummyStorageTexture!;
    }

    // -------------------------------------------------------------------------
    // Lightweight Zero-Dependency SPIR-V Binary Reflector
    // -------------------------------------------------------------------------

    private SpirVReflection ReflectSpirV(byte[] spirvBytes, ShaderPreviewProgramKind programKind, int runtimeTextureCount)
    {
        if (spirvBytes.Length < 20 || (spirvBytes.Length & 3) != 0)
        {
            throw new InvalidDataException($"Invalid SPIR-V bytecode length ({spirvBytes.Length}).");
        }

        ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(spirvBytes);
        if (words[0] != SpirVHeaderMagic)
        {
            throw new InvalidDataException($"Invalid SPIR-V magic 0x{words[0]:X8}.");
        }

        if (words[3] == 0 || words[4] != 0 || words[1] < 0x10000 || words[1] > (_caps.ApiMinor >= 2 ? 0x10500u : 0x10300u))
            throw new InvalidDataException("Invalid or unsupported SPIR-V header.");

        var entryPoints = new List<SpirVEntryPoint>();
        var names = new Dictionary<uint, string>();
        var locations = new Dictionary<uint, uint>();
        var bindings = new Dictionary<uint, uint>();
        var descriptorSets = new Dictionary<uint, uint>();
        var builtIns = new HashSet<uint>();
        var bufferBlockTypes = new HashSet<uint>();

        var intTypes = new Dictionary<uint, (uint Width, uint Signedness)>();
        var floatTypes = new HashSet<uint>();
        var vectorTypes = new Dictionary<uint, (uint ComponentType, uint Count)>();
        var imageTypes = new Dictionary<uint, (uint Dim, uint Arrayed, uint Sampled)>();
        var samplerTypes = new HashSet<uint>();
        var sampledImageTypes = new Dictionary<uint, uint>(); // id -> imageTypeId
        var runtimeArrays = new Dictionary<uint, uint>();
        var arrayTypes = new Dictionary<uint, (uint ElementType, uint LengthId)>();
        var pointerTypes = new Dictionary<uint, (uint StorageClass, uint PointeeType)>();
        var uintConstants = new Dictionary<uint, uint>();
        var variables = new List<(uint ResultType, uint ResultId, uint StorageClass)>();
        int outputVertices = 0;

        int pos = 5;
        while (pos < words.Length)
        {
            uint header = words[pos];
            int wordCount = (int)(header >> 16);
            uint opcode = header & 0xFFFFu;
            if (wordCount <= 0 || pos + wordCount > words.Length)
            {
                throw new InvalidDataException($"Invalid SPIR-V instruction at word {pos}.");
            }

            switch (opcode)
            {
                case 5 when wordCount >= 3: // OpName
                {
                    uint target = words[pos + 1];
                    names[target] = ReadSpirVString(words.Slice(pos + 2, wordCount - 2));
                    break;
                }
                case 15 when wordCount >= 4: // OpEntryPoint
                {
                    uint execModel = words[pos + 1];
                    string epName = ReadSpirVString(words.Slice(pos + 3, wordCount - 3));
                    entryPoints.Add(new SpirVEntryPoint(execModel, epName));
                    break;
                }
                case 16 when wordCount >= 4: // OpExecutionMode
                {
                    uint mode = words[pos + 2];
                    if (mode == 1) // OutputVertices
                    {
                        outputVertices = (int)words[pos + 3];
                    }
                    break;
                }
                case 21 when wordCount >= 4: // OpTypeInt
                {
                    intTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 22 when wordCount >= 3: // OpTypeFloat
                {
                    floatTypes.Add(words[pos + 1]);
                    break;
                }
                case 23 when wordCount >= 4: // OpTypeVector
                {
                    vectorTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 25 when wordCount >= 9: // OpTypeImage
                {
                    imageTypes[words[pos + 1]] = (words[pos + 3], words[pos + 5], words[pos + 7]);
                    break;
                }
                case 26 when wordCount >= 2: // OpTypeSampler
                {
                    samplerTypes.Add(words[pos + 1]);
                    break;
                }
                case 27 when wordCount >= 3: // OpTypeSampledImage
                {
                    sampledImageTypes[words[pos + 1]] = words[pos + 2];
                    break;
                }
                case 17 when wordCount == 3 && words[pos + 1] is 5302 or 5307:
                    if (!Capabilities.SupportsBindlessTextures)
                        throw new NotSupportedException("Vulkan sampled image descriptor indexing is unavailable.");
                    break;
                case 29 when wordCount == 3: // OpTypeRuntimeArray
                    runtimeArrays.Add(words[pos + 1], words[pos + 2]);
                    break;
                case 28 when wordCount >= 4: // OpTypeArray
                {
                    arrayTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 32 when wordCount >= 4: // OpTypePointer
                {
                    pointerTypes[words[pos + 1]] = (words[pos + 2], words[pos + 3]);
                    break;
                }
                case 43 when wordCount >= 4: // OpConstant
                {
                    uintConstants[words[pos + 2]] = words[pos + 3];
                    break;
                }
                case 59 when wordCount >= 4: // OpVariable
                {
                    variables.Add((words[pos + 1], words[pos + 2], words[pos + 3]));
                    break;
                }
                case 71 when wordCount >= 3: // OpDecorate
                {
                    uint target = words[pos + 1];
                    uint decoration = words[pos + 2];
                    if (decoration == 3) // BufferBlock
                    {
                        bufferBlockTypes.Add(target);
                    }
                    else if (decoration == 11) // BuiltIn
                    {
                        builtIns.Add(target);
                    }
                    else if (decoration == 30 && wordCount >= 4) // Location
                    {
                        locations[target] = words[pos + 3];
                    }
                    else if (decoration == 33 && wordCount >= 4) // Binding
                    {
                        bindings[target] = words[pos + 3];
                    }
                    else if (decoration == 34 && wordCount >= 4) // DescriptorSet
                    {
                        descriptorSets[target] = words[pos + 3];
                    }
                    break;
                }
            }

            pos += wordCount;
        }

        var reflectedInputs = new List<SpirVVertexInput>();
        var reflectedBindings = new List<SpirVDescriptorBinding>();

        foreach (var (ptrTypeId, varId, storageClass) in variables)
        {
            if (!pointerTypes.TryGetValue(ptrTypeId, out var ptrInfo))
            {
                continue;
            }

            uint pointeeType = ptrInfo.PointeeType;
            string name = names.GetValueOrDefault(varId, string.Empty);

            // Vertex shader inputs (StorageClass.Input == 1)
            if (programKind == ShaderPreviewProgramKind.Vertex && storageClass == 1 &&
                !builtIns.Contains(varId) && locations.TryGetValue(varId, out uint loc))
            {
                int compCount = 4;
                VertexComponentKind compKind = VertexComponentKind.Float;
                if (vectorTypes.TryGetValue(pointeeType, out var vec))
                {
                    compCount = (int)vec.Count;
                    compKind = ClassifyScalar(vec.ComponentType, floatTypes, intTypes);
                }
                else
                {
                    compCount = 1;
                    compKind = ClassifyScalar(pointeeType, floatTypes, intTypes);
                }
                reflectedInputs.Add(new SpirVVertexInput((int)loc, name, compCount, compKind));
                continue;
            }

            // Descriptor bindings: UniformConstant(0), Uniform(2), StorageBuffer(12)
            if (!bindings.TryGetValue(varId, out uint bindingNum))
            {
                if (storageClass is 0 or 2 or 12)
                    throw new InvalidDataException($"SPIR-V resource {varId} has no binding.");
                continue;
            }
            if (!descriptorSets.TryGetValue(varId, out uint rawSet))
                throw new InvalidDataException($"SPIR-V resource {varId} has no descriptor set.");
            if (rawSet > 32u)
            {
                throw new InvalidDataException($"SPIR-V variable declares descriptor set {rawSet} exceeding supported maximum 32.");
            }
            int setNum = (int)rawSet;

            int descriptorCount = 1;
            uint baseType = pointeeType;
            bool runtime = runtimeArrays.TryGetValue(baseType, out uint elementType);
            if (runtime)
            {
                if (!Capabilities.SupportsBindlessTextures || storageClass != 0 ||
                    !(sampledImageTypes.ContainsKey(elementType) ||
                      imageTypes.TryGetValue(elementType, out var image) && image.Sampled == 1))
                    throw new NotSupportedException("Runtime arrays require enabled sampled image descriptor indexing.");
                if (runtimeTextureCount <= 0 || runtimeTextureCount > Capabilities.MaxBindlessTextures)
                    throw new InvalidDataException($"RuntimeTextureCount must be between 1 and {Capabilities.MaxBindlessTextures}.");
                descriptorCount = runtimeTextureCount;
                baseType = elementType;
            }
            else if (arrayTypes.TryGetValue(baseType, out var arrInfo))
            {
                baseType = arrInfo.ElementType;
                if (uintConstants.TryGetValue(arrInfo.LengthId, out uint len) && len > 0)
                {
                    if (len > 1024u)
                    {
                        throw new InvalidDataException($"SPIR-V descriptor array length {len} exceeds supported maximum 1024.");
                    }
                    descriptorCount = (int)len;
                }
                else throw new InvalidDataException("Descriptor array length is unresolved.");
            }
            if (bindingNum > 65536 - descriptorCount)
                throw new InvalidDataException("Descriptor range exceeds the packed binding space.");

            if (storageClass == 0) // UniformConstant
            {
                if (samplerTypes.Contains(baseType))
                {
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_SAMPLER,
                        descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
                }
                else if (sampledImageTypes.TryGetValue(baseType, out uint imgTypeId))
                {
                    var texDim = ResolveImageDimension(imageTypes, imgTypeId);
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER,
                        descriptorCount, texDim, name, runtime));
                }
                else if (imageTypes.TryGetValue(baseType, out var imgInfo))
                {
                    var texDim = ResolveImageDimension(imgInfo);
                    uint descType = imgInfo.Sampled == 2u ? VK_DESCRIPTOR_TYPE_STORAGE_IMAGE : VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
                    reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                        descriptorCount, texDim, name, runtime));
                }
            }
            else if (storageClass == 2) // Uniform (UBO or legacy SPIR-V 1.0 BufferBlock SSBO)
            {
                uint descType = bufferBlockTypes.Contains(baseType)
                    ? VK_DESCRIPTOR_TYPE_STORAGE_BUFFER
                    : VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, descType,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
            else if (storageClass == 12) // StorageBuffer
            {
                reflectedBindings.Add(new SpirVDescriptorBinding(setNum, (int)bindingNum, VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                    descriptorCount, ShaderPreviewTextureDimension.Texture2D, name));
            }
        }

        int images = 0, samplers = 0, resources = 0;
        foreach (var binding in reflectedBindings)
        {
            if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                images += binding.DescriptorCount;
            if (binding.DescriptorType is VK_DESCRIPTOR_TYPE_SAMPLER or VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER)
                samplers += binding.DescriptorCount;
            if (binding.DescriptorType != VK_DESCRIPTOR_TYPE_SAMPLER)
                resources += binding.DescriptorCount;
        }
        if (images > _limits.MaxPerStageDescriptorSampledImages || samplers > _limits.MaxPerStageDescriptorSamplers ||
            resources > _limits.MaxPerStageResources)
            throw new NotSupportedException($"{programKind} shader exceeds per-stage Vulkan descriptor limits.");
        reflectedInputs.Sort(static (a, b) => a.Location.CompareTo(b.Location));
        return new SpirVReflection(entryPoints, reflectedInputs, reflectedBindings, outputVertices);
    }

    private static VertexComponentKind ClassifyScalar(
        uint scalarTypeId,
        HashSet<uint> floatTypes,
        Dictionary<uint, (uint Width, uint Signedness)> intTypes)
    {
        if (floatTypes.Contains(scalarTypeId)) return VertexComponentKind.Float;
        if (intTypes.TryGetValue(scalarTypeId, out var info))
        {
            return info.Signedness != 0 ? VertexComponentKind.SInt32 : VertexComponentKind.UInt32;
        }
        return VertexComponentKind.Float;
    }

    private static ShaderPreviewTextureDimension ResolveImageDimension(
        Dictionary<uint, (uint Dim, uint Arrayed, uint Sampled)> imageTypes, uint imgTypeId) =>
        imageTypes.TryGetValue(imgTypeId, out var info) ? ResolveImageDimension(info) : ShaderPreviewTextureDimension.Texture2D;

    private static ShaderPreviewTextureDimension ResolveImageDimension((uint Dim, uint Arrayed, uint Sampled) info) => info.Dim switch
    {
        2u => ShaderPreviewTextureDimension.Texture3D,
        3u when info.Arrayed != 0 => ShaderPreviewTextureDimension.TextureCubeArray,
        3u => ShaderPreviewTextureDimension.Cube,
        1u when info.Arrayed != 0 => ShaderPreviewTextureDimension.Texture2DArray,
        _ => ShaderPreviewTextureDimension.Texture2D
    };

    private static string ReadSpirVString(ReadOnlySpan<uint> words)
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(words);
        int zero = bytes.IndexOf((byte)0);
        if (zero < 0) throw new InvalidDataException("Unterminated SPIR-V string.");
        return Encoding.UTF8.GetString(bytes.Slice(0, zero));
    }

    private static List<MergedDescriptorSet> MergeDescriptorBindings(IReadOnlyList<CompiledSpirVStage> stages)
    {
        var map = new Dictionary<(int Set, int Binding), MergedDescriptorBindingBuilder>();

        foreach (var stage in stages)
        {
            foreach (var b in stage.Reflection.DescriptorBindings)
            {
                int associatedSampler = -1;
                if (stage.LegacyStage != null)
                {
                    foreach (var texBind in stage.LegacyStage.Textures)
                    {
                        if (texBind.DescriptorSet == b.Set && texBind.Slot == PackDescriptorSlot(b.Set, b.Binding))
                        {
                            associatedSampler = texBind.SamplerSlot < 0 ? -1 : texBind.SamplerSlot & 0xffff;
                            break;
                        }
                    }
                }

                var key = (b.Set, b.Binding);
                if (!map.TryGetValue(key, out var builder))
                {
                    builder = new MergedDescriptorBindingBuilder(b.Set, b.Binding, b.DescriptorType, b.DescriptorCount, b.TextureDimension, associatedSampler);
                    builder.SourceSlot = stage.FromDxbc ? b.Binding & 255 : b.Binding;
                    builder.IsRuntimeArray = b.IsRuntimeArray;
                    map.Add(key, builder);
                }
                else
                {
                    if (builder.DescriptorCount != b.DescriptorCount || builder.DescriptorType != b.DescriptorType ||
                        builder.TextureDimension != b.TextureDimension || builder.IsRuntimeArray != b.IsRuntimeArray ||
                        builder.Stages.Contains(stage.ProgramKind))
                        throw new InvalidDataException($"Incompatible SPIR-V descriptors at set {b.Set}, binding {b.Binding}.");
                    if (builder.AssociatedSamplerSlot < 0 && associatedSampler >= 0)
                    {
                        builder.AssociatedSamplerSlot = associatedSampler;
                    }
                }

                builder.Strict |= stage.Translated || b.IsRuntimeArray;
                builder.StageFlags |= stage.VkStageBit;
                if (!builder.Stages.Contains(stage.ProgramKind))
                {
                    builder.Stages.Add(stage.ProgramKind);
                }
            }
        }

        return map.Values
            .GroupBy(b => b.Set)
            .OrderBy(g => g.Key)
            .Select(g => new MergedDescriptorSet(
                g.Key,
                g.OrderBy(x => x.Binding)
                 .Select(x => new MergedDescriptorBinding(
                     x.Set, x.Binding, x.DescriptorType, x.DescriptorCount, x.StageFlags,
                     x.TextureDimension, x.Stages.ToArray(), x.AssociatedSamplerSlot, x.IsRuntimeArray, x.Strict, x.SourceSlot))
                 .ToArray()))
            .ToList();
    }

    private static VkVertexInputBindingDescription[] BuildVertexBindingDescriptions(
        VkVertexInputAttributeDescription[] vertexAttributes,
        int vertexStride,
        PreviewVertexLayoutKind layout)
    {
        if (vertexAttributes.Length == 0)
        {
            return [];
        }
        if (layout == PreviewVertexLayoutKind.Monolithic240)
        {
            if (vertexStride <= 0)
            {
                return [];
            }
            return
            [
                new VkVertexInputBindingDescription
                {
                    Binding = 0,
                    Stride = (uint)vertexStride,
                    InputRate = VK_VERTEX_INPUT_RATE_VERTEX
                }
            ];
        }

        int[] strides = ShaderPreviewRenderer.GetVertexStreamStrides(layout, vertexStride);
        var bindings = new VkVertexInputBindingDescription[strides.Length];
        for (int i = 0; i < strides.Length; i++)
        {
            bindings[i] = new VkVertexInputBindingDescription
            {
                Binding = (uint)i,
                Stride = (uint)Math.Max(0, strides[i]),
                InputRate = VK_VERTEX_INPUT_RATE_VERTEX
            };
        }
        return bindings;
    }

    private static VkVertexInputAttributeDescription[] BuildVertexAttributeDescriptions(
        IReadOnlyList<SpirVVertexInput> spirvInputs,
        IReadOnlyList<PreviewVertexAttribute> descAttrs,
        int vertexStride,
        PreviewVertexLayoutKind layout,
        IReadOnlyDictionary<int, int>? channels)
    {
        if (spirvInputs.Count == 0 || descAttrs.Count == 0 || (layout == PreviewVertexLayoutKind.Monolithic240 && vertexStride <= 0))
        {
            return [];
        }

        var result = new List<VkVertexInputAttributeDescription>(spirvInputs.Count);
        foreach (var input in spirvInputs)
        {
            PreviewVertexAttribute? matched = channels == null ? MatchVertexAttribute(input, descAttrs)
                : MatchUnityChannel(input.Location, channels, descAttrs);
            if (matched is { } attr)
            {
                int byteOffset = attr.ByteOffset;
                if (layout == PreviewVertexLayoutKind.Monolithic240 &&
                    attr.SemanticName.Equals("BLENDINDICES", StringComparison.OrdinalIgnoreCase) &&
                    attr.SemanticIndex == 0 &&
                    input.ComponentKind == VertexComponentKind.Float &&
                    byteOffset == 208 &&
                    vertexStride >= 240)
                {
                    byteOffset = 224;
                }
                result.Add(new VkVertexInputAttributeDescription
                {
                    Location = (uint)input.Location,
                    Binding = (uint)Math.Max(0, attr.InputSlot),
                    Format = MapVertexAttributeFormat(attr.ComponentCount, attr.Format, input.ComponentKind),
                    Offset = (uint)Math.Max(0, byteOffset)
                });
            }
            else throw new InvalidDataException($"Missing vertex attribute at SPIR-V location {input.Location}.");
        }
        return result.ToArray();
    }

    private static PreviewVertexAttribute MatchUnityChannel(int location, IReadOnlyDictionary<int, int> channels,
        IReadOnlyList<PreviewVertexAttribute> attributes)
    {
        if (!channels.TryGetValue(location, out int source))
            throw new InvalidDataException($"No Unity channel for SPIR-V vertex location {location}.");
        var (semantic, index) = source switch
        {
            0 => ("POSITION", 0), 1 => ("NORMAL", 0), 2 => ("TANGENT", 0), 3 => ("COLOR", 0),
            >= 4 and <= 11 => ("TEXCOORD", source - 4),
            12 => ("BLENDWEIGHT", 0), 13 => ("BLENDINDICES", 0),
            _ => throw new NotSupportedException($"Unsupported Unity vertex channel {source}.")
        };
        foreach (var attribute in attributes)
            if (attribute.SemanticIndex == index && attribute.SemanticName.Equals(semantic, StringComparison.OrdinalIgnoreCase))
                return attribute;
        throw new InvalidDataException($"Missing Unity vertex attribute {semantic}{index}.");
    }

    private static PreviewVertexAttribute? MatchVertexAttribute(SpirVVertexInput input, IReadOnlyList<PreviewVertexAttribute> attrs)
    {
        if (!string.IsNullOrEmpty(input.Name))
        {
            string normalized = NormalizeSemanticName(input.Name);
            for (int i = 0; i < attrs.Count; i++)
            {
                var a = attrs[i];
                string withIndex = $"{a.SemanticName}{a.SemanticIndex}";
                if (normalized.Equals(withIndex, StringComparison.OrdinalIgnoreCase) ||
                    (a.SemanticIndex == 0 && normalized.Equals(a.SemanticName, StringComparison.OrdinalIgnoreCase)))
                {
                    return a;
                }
            }
        }

        if (input.Location >= 0 && input.Location < attrs.Count)
        {
            return attrs[input.Location];
        }

        return null;
    }

    private static string NormalizeSemanticName(string spirvName)
    {
        if (spirvName.StartsWith("in_", StringComparison.OrdinalIgnoreCase))
            return spirvName[3..];
        if (spirvName.StartsWith("vs_", StringComparison.OrdinalIgnoreCase))
            return spirvName[3..];
        if (spirvName.StartsWith("a_", StringComparison.OrdinalIgnoreCase))
            return spirvName[2..];
        return spirvName;
    }

    private static uint MapVertexAttributeFormat(int componentCount, PreviewVertexAttributeFormat attrFormat, VertexComponentKind spirvKind)
    {
        if (attrFormat == PreviewVertexAttributeFormat.Unorm8)
        {
            return VK_FORMAT_R8G8B8A8_UNORM;
        }
        int count = Math.Clamp(componentCount, 1, 4);
        if (attrFormat == PreviewVertexAttributeFormat.UInt32 || spirvKind == VertexComponentKind.UInt32)
        {
            return count switch
            {
                1 => VK_FORMAT_R32_UINT,
                2 => VK_FORMAT_R32G32_UINT,
                3 => VK_FORMAT_R32G32B32_UINT,
                _ => VK_FORMAT_R32G32B32A32_UINT
            };
        }
        if (spirvKind == VertexComponentKind.SInt32)
        {
            return count switch
            {
                1 => VK_FORMAT_R32_SINT,
                2 => VK_FORMAT_R32G32_SINT,
                3 => VK_FORMAT_R32G32B32_SINT,
                _ => VK_FORMAT_R32G32B32A32_SINT
            };
        }
        return count switch
        {
            1 => VK_FORMAT_R32_SFLOAT,
            2 => VK_FORMAT_R32G32_SFLOAT,
            3 => VK_FORMAT_R32G32B32_SFLOAT,
            _ => VK_FORMAT_R32G32B32A32_SFLOAT
        };
    }

    // -------------------------------------------------------------------------
    // Format Mapping & CPU Decode/Expand Helpers
    // -------------------------------------------------------------------------

    private ResolvedVkFormat ResolveTextureFormat(PreviewTextureFormat format, bool srgb = false) => format switch
    {
        PreviewTextureFormat.Rgba32Float => new(VK_FORMAT_R32G32B32A32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba16Float => new(VK_FORMAT_R16G16B16A16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rgba8Unorm => new(srgb ? VK_FORMAT_R8G8B8A8_SRGB : VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg16Float => new(VK_FORMAT_R16G16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth32Float => new(VK_FORMAT_D32_SFLOAT, VK_IMAGE_ASPECT_DEPTH_BIT, true, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R32Float => new(VK_FORMAT_R32_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Depth24Stencil8 => _caps.SupportsD24UnormS8Uint
            ? new(VK_FORMAT_D24_UNORM_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None)
            : new(VK_FORMAT_D32_SFLOAT_S8_UINT, VK_IMAGE_ASPECT_DEPTH_BIT | VK_IMAGE_ASPECT_STENCIL_BIT, true, true, false, CpuUploadTransform.None),
        PreviewTextureFormat.Rg8Unorm => new(VK_FORMAT_R8G8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Float => new(VK_FORMAT_R16_SFLOAT, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R16Unorm => new(VK_FORMAT_R16_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.R8Unorm => new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.A8Unorm => new(VK_FORMAT_R8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.Bgra8Unorm => new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None),
        PreviewTextureFormat.B5G6R5Unorm => _caps.SupportsR5G6B5
            ? new(VK_FORMAT_R5G6B5_UNORM_PACK16, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.None)
            : new(VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.ExpandB5G6R5),
        // DXGI_FORMAT_B4G4R4A4_UNORM packs bits 15..12=A, 11..8=R, 7..4=G, 3..0=B (A4R4G4B4),
        // whereas core VK_FORMAT_B4G4R4A4_UNORM_PACK16 packs B,G,R,A. Always expand on CPU to RGBA8.
        PreviewTextureFormat.B4G4R4A4Unorm =>
            new(VK_FORMAT_R8G8B8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.ExpandB4G4R4A4),
        PreviewTextureFormat.Bc1Unorm => _caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC1_RGBA_SRGB_BLOCK : VK_FORMAT_BC1_RGBA_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc3Unorm => _caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC3_SRGB_BLOCK : VK_FORMAT_BC3_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc4Unorm => _caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC4_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc5Unorm => _caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC5_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc6hUf16 => _caps.SupportsTextureCompressionBc
            ? new(VK_FORMAT_BC6H_UFLOAT_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        PreviewTextureFormat.Bc7Unorm => _caps.SupportsTextureCompressionBc
            ? new(srgb ? VK_FORMAT_BC7_SRGB_BLOCK : VK_FORMAT_BC7_UNORM_BLOCK, VK_IMAGE_ASPECT_COLOR_BIT, false, false, true, CpuUploadTransform.None)
            : new(srgb ? VK_FORMAT_B8G8R8A8_SRGB : VK_FORMAT_B8G8R8A8_UNORM, VK_IMAGE_ASPECT_COLOR_BIT, false, false, false, CpuUploadTransform.DecodeBcToBgra8),
        _ => throw new NotSupportedException($"Unsupported preview texture format {format}.")
    };

    private static byte[] PackTight2D(ReadOnlySpan<byte> src, int width, int height, int bytesPerPixel, int rowPitch)
    {
        int tightRowBytes = checked(width * bytesPerPixel);
        int totalBytes = checked(tightRowBytes * height);
        if (rowPitch <= tightRowBytes && src.Length >= totalBytes)
        {
            return src[..totalBytes].ToArray();
        }
        var tight = new byte[totalBytes];
        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * rowPitch;
            if (srcOffset + tightRowBytes <= src.Length)
            {
                src.Slice(srcOffset, tightRowBytes).CopyTo(tight.AsSpan(y * tightRowBytes, tightRowBytes));
            }
        }
        return tight;
    }

    private static byte[][] GenerateRgba8MipChain(byte[] mip0, int width, int height, int mipCount, bool srgb)
    {
        var levels = new byte[mipCount][];
        levels[0] = mip0;
        int prevW = width;
        int prevH = height;

        for (int mip = 1; mip < mipCount; mip++)
        {
            int nextW = Math.Max(1, prevW >> 1);
            int nextH = Math.Max(1, prevH >> 1);
            byte[] prev = levels[mip - 1];
            byte[] next = new byte[checked(nextW * nextH * 4)];

            for (int y = 0; y < nextH; y++)
            {
                int sy0 = Math.Min(prevH - 1, y * 2);
                int sy1 = Math.Min(prevH - 1, sy0 + 1);
                for (int x = 0; x < nextW; x++)
                {
                    int sx0 = Math.Min(prevW - 1, x * 2);
                    int sx1 = Math.Min(prevW - 1, sx0 + 1);

                    int i00 = (sy0 * prevW + sx0) * 4;
                    int i10 = (sy0 * prevW + sx1) * 4;
                    int i01 = (sy1 * prevW + sx0) * 4;
                    int i11 = (sy1 * prevW + sx1) * 4;
                    int dst = (y * nextW + x) * 4;

                    if (srgb)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            float avg = 0.25f * (
                                SrgbByteToLinear(prev[i00 + c]) +
                                SrgbByteToLinear(prev[i10 + c]) +
                                SrgbByteToLinear(prev[i01 + c]) +
                                SrgbByteToLinear(prev[i11 + c]));
                            next[dst + c] = LinearToSrgbByte(avg);
                        }
                    }
                    else
                    {
                        next[dst + 0] = (byte)((prev[i00 + 0] + prev[i10 + 0] + prev[i01 + 0] + prev[i11 + 0] + 2) >> 2);
                        next[dst + 1] = (byte)((prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1] + 2) >> 2);
                        next[dst + 2] = (byte)((prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2] + 2) >> 2);
                    }
                    next[dst + 3] = (byte)((prev[i00 + 3] + prev[i10 + 3] + prev[i01 + 3] + prev[i11 + 3] + 2) >> 2);
                }
            }

            levels[mip] = next;
            prevW = nextW;
            prevH = nextH;
        }

        return levels;
    }

    private static float SrgbByteToLinear(byte value)
    {
        float s = value / 255f;
        return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    }

    private static byte LinearToSrgbByte(float linear)
    {
        float c = Math.Clamp(linear, 0f, 1f);
        float s = c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }

    private static byte[] PrepareUploadBytes2D(PreviewTextureFormat format, ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h)
    {
        switch (resolved.UploadTransform)
        {
            case CpuUploadTransform.None:
                return src.ToArray();
            case CpuUploadTransform.DecodeBcToBgra8:
            {
                var decoded = new byte[checked(w * h * 4)];
                DecodeCompressedBlockSlice(format, src, w, h, decoded);
                return decoded;
            }
            case CpuUploadTransform.ExpandB5G6R5:
            {
                var dst = new byte[checked(w * h * 4)];
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                for (int i = 0; i < w * h && i < pixels.Length; i++)
                {
                    ushort p = pixels[i];
                    dst[i * 4 + 0] = (byte)(((p >> 11) & 0x1F) * 255 / 31);
                    dst[i * 4 + 1] = (byte)(((p >> 5) & 0x3F) * 255 / 63);
                    dst[i * 4 + 2] = (byte)((p & 0x1F) * 255 / 31);
                    dst[i * 4 + 3] = 255;
                }
                return dst;
            }
            case CpuUploadTransform.ExpandB4G4R4A4:
            {
                var dst = new byte[checked(w * h * 4)];
                var pixels = MemoryMarshal.Cast<byte, ushort>(src);
                for (int i = 0; i < w * h && i < pixels.Length; i++)
                {
                    ushort p = pixels[i];
                    dst[i * 4 + 0] = (byte)(((p >> 8) & 0xF) * 17);
                    dst[i * 4 + 1] = (byte)(((p >> 4) & 0xF) * 17);
                    dst[i * 4 + 2] = (byte)((p & 0xF) * 17);
                    dst[i * 4 + 3] = (byte)(((p >> 12) & 0xF) * 17);
                }
                return dst;
            }
            default:
                return src.ToArray();
        }
    }

    private static byte[] PrepareUploadBytes3D(PreviewTextureFormat format, ResolvedVkFormat resolved, ReadOnlySpan<byte> src, int w, int h, int d)
    {
        if (resolved.UploadTransform == CpuUploadTransform.None)
        {
            return src.ToArray();
        }
        if (resolved.UploadTransform == CpuUploadTransform.DecodeBcToBgra8)
        {
            int sliceBytes = CompressedSliceBytes(format, w, h);
            var decoded = new byte[checked(w * h * d * 4)];
            for (int z = 0; z < d; z++)
            {
                DecodeCompressedBlockSlice(format, src.Slice(z * sliceBytes, sliceBytes), w, h,
                    decoded.AsSpan(z * w * h * 4, w * h * 4));
            }
            return decoded;
        }
        return PrepareUploadBytes2D(format, resolved, src, w, h * d);
    }

    private static ReadOnlySpan<byte> GetSubresourceSlice(ReadOnlySpan<byte> initialData,
        ReadOnlySpan<PreviewTextureSubresource> subresources, int index)
    {
        if (subresources.IsEmpty)
        {
            return index == 0 ? initialData : default;
        }
        if ((uint)index >= (uint)subresources.Length)
        {
            throw new InvalidDataException($"Missing subresource descriptor at index {index}.");
        }
        var sub = subresources[index];
        return initialData.Slice(sub.Offset, sub.Length);
    }

    private static int CompressedSliceBytes(PreviewTextureFormat format, int w, int h)
    {
        int cols = (w + 3) / 4;
        int rows = (h + 3) / 4;
        return checked(cols * rows * PreviewTextureFormatInfo.GetBytesPerBlock(format));
    }

    private static void DecodeCompressedBlockSlice(PreviewTextureFormat format, ReadOnlySpan<byte> compressed,
        int width, int height, Span<byte> bgraOut)
    {
        bool ok = format switch
        {
            PreviewTextureFormat.Bc1Unorm => TextureDecoder.DecodeDXT1(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc3Unorm => TextureDecoder.DecodeDXT5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc4Unorm => TextureDecoder.DecodeBC4(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc5Unorm => TextureDecoder.DecodeBC5(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc6hUf16 => TextureDecoder.DecodeBC6(compressed, width, height, bgraOut),
            PreviewTextureFormat.Bc7Unorm => TextureDecoder.DecodeBC7(compressed, width, height, bgraOut),
            _ => throw new NotSupportedException($"CPU fallback decode is not implemented for {format}.")
        };
        if (!ok)
        {
            throw new InvalidDataException($"Texture2DDecoder failed to decode {format} ({width}x{height}).");
        }
    }

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1UL) & ~(alignment - 1UL);

    private static uint MapBufferUsage(PreviewBufferKind kind) => kind switch
    {
        PreviewBufferKind.Vertex => VK_BUFFER_USAGE_VERTEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.Index or PreviewBufferKind.Index16 => VK_BUFFER_USAGE_INDEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.Constant => VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        PreviewBufferKind.StructuredShaderResource => VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static uint MapSampleCount(int sampleCount) => sampleCount switch
    {
        <= 1 => VK_SAMPLE_COUNT_1_BIT,
        2 => VK_SAMPLE_COUNT_2_BIT,
        4 => VK_SAMPLE_COUNT_4_BIT,
        8 => VK_SAMPLE_COUNT_8_BIT,
        16 => VK_SAMPLE_COUNT_16_BIT,
        _ => throw new NotSupportedException($"Unsupported MSAA sample count {sampleCount}.")
    };

    private static uint MapTopology(PreviewPrimitiveTopology topology) => topology switch
    {
        PreviewPrimitiveTopology.TriangleList => VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST,
        PreviewPrimitiveTopology.TrianglePatchList => VK_PRIMITIVE_TOPOLOGY_PATCH_LIST,
        PreviewPrimitiveTopology.PointList => VK_PRIMITIVE_TOPOLOGY_POINT_LIST,
        _ => throw new ArgumentOutOfRangeException(nameof(topology))
    };

    private static uint MapCompareOp(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Never => VK_COMPARE_OP_NEVER,
        ShaderPreviewDepth.Less => VK_COMPARE_OP_LESS,
        ShaderPreviewDepth.Equal => VK_COMPARE_OP_EQUAL,
        ShaderPreviewDepth.LEqual => VK_COMPARE_OP_LESS_OR_EQUAL,
        ShaderPreviewDepth.Greater => VK_COMPARE_OP_GREATER,
        ShaderPreviewDepth.NotEqual => VK_COMPARE_OP_NOT_EQUAL,
        ShaderPreviewDepth.GEqual => VK_COMPARE_OP_GREATER_OR_EQUAL,
        ShaderPreviewDepth.Always or ShaderPreviewDepth.Off => VK_COMPARE_OP_ALWAYS,
        _ => VK_COMPARE_OP_LESS_OR_EQUAL
    };

    private static uint MapStencilOp(ShaderPreviewStencilOp op) => op switch
    {
        ShaderPreviewStencilOp.Keep => VK_STENCIL_OP_KEEP,
        ShaderPreviewStencilOp.Zero => VK_STENCIL_OP_ZERO,
        ShaderPreviewStencilOp.Replace => VK_STENCIL_OP_REPLACE,
        ShaderPreviewStencilOp.IncrSat => VK_STENCIL_OP_INCREMENT_AND_CLAMP,
        ShaderPreviewStencilOp.DecrSat => VK_STENCIL_OP_DECREMENT_AND_CLAMP,
        ShaderPreviewStencilOp.Invert => VK_STENCIL_OP_INVERT,
        ShaderPreviewStencilOp.IncrWrap => VK_STENCIL_OP_INCREMENT_AND_WRAP,
        ShaderPreviewStencilOp.DecrWrap => VK_STENCIL_OP_DECREMENT_AND_WRAP,
        _ => VK_STENCIL_OP_KEEP
    };

    private static VkStencilOpState MapStencilFace(ShaderPreviewStencilFace face, byte readMask, byte writeMask, byte reference) => new()
    {
        FailOp = MapStencilOp(face.Fail),
        PassOp = MapStencilOp(face.Pass),
        DepthFailOp = MapStencilOp(face.DepthFail),
        CompareOp = MapCompareOp(face.Function),
        CompareMask = readMask,
        WriteMask = writeMask,
        Reference = reference
    };

    private static VkPipelineColorBlendAttachmentState BuildBlendAttachment(
        bool blend,
        ShaderPreviewBlend srcColor,
        ShaderPreviewBlend dstColor,
        ShaderPreviewBlend srcAlpha,
        ShaderPreviewBlend dstAlpha,
        ShaderPreviewBlendOp colorOp,
        ShaderPreviewBlendOp alphaOp,
        byte colorMask) => new()
        {
            BlendEnable = blend ? VK_TRUE : VK_FALSE,
            SrcColorBlendFactor = MapBlendFactor(srcColor, alpha: false),
            DstColorBlendFactor = MapBlendFactor(dstColor, alpha: false),
            ColorBlendOp = MapBlendOp(colorOp),
            SrcAlphaBlendFactor = MapBlendFactor(srcAlpha, alpha: true),
            DstAlphaBlendFactor = MapBlendFactor(dstAlpha, alpha: true),
            AlphaBlendOp = MapBlendOp(alphaOp),
            ColorWriteMask = (uint)(colorMask & 0x0F)
        };

    private static uint MapBlendFactor(ShaderPreviewBlend factor, bool alpha) => factor switch
    {
        ShaderPreviewBlend.Zero => VK_BLEND_FACTOR_ZERO,
        ShaderPreviewBlend.One => VK_BLEND_FACTOR_ONE,
        ShaderPreviewBlend.SrcColor => alpha ? VK_BLEND_FACTOR_SRC_ALPHA : VK_BLEND_FACTOR_SRC_COLOR,
        ShaderPreviewBlend.OneMinusSrcColor => alpha ? VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA : VK_BLEND_FACTOR_ONE_MINUS_SRC_COLOR,
        ShaderPreviewBlend.DstColor => alpha ? VK_BLEND_FACTOR_DST_ALPHA : VK_BLEND_FACTOR_DST_COLOR,
        ShaderPreviewBlend.OneMinusDstColor => alpha ? VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA : VK_BLEND_FACTOR_ONE_MINUS_DST_COLOR,
        ShaderPreviewBlend.SrcAlpha => VK_BLEND_FACTOR_SRC_ALPHA,
        ShaderPreviewBlend.OneMinusSrcAlpha => VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA,
        ShaderPreviewBlend.DstAlpha => VK_BLEND_FACTOR_DST_ALPHA,
        ShaderPreviewBlend.OneMinusDstAlpha => VK_BLEND_FACTOR_ONE_MINUS_DST_ALPHA,
        ShaderPreviewBlend.SrcAlphaSaturate => alpha ? VK_BLEND_FACTOR_ONE : VK_BLEND_FACTOR_SRC_ALPHA_SATURATE,
        _ => throw new NotSupportedException($"Unsupported blend factor {factor}.")
    };

    private static uint MapBlendOp(ShaderPreviewBlendOp op) => op switch
    {
        ShaderPreviewBlendOp.Add => VK_BLEND_OP_ADD,
        ShaderPreviewBlendOp.Sub => VK_BLEND_OP_SUBTRACT,
        ShaderPreviewBlendOp.RevSub => VK_BLEND_OP_REVERSE_SUBTRACT,
        ShaderPreviewBlendOp.Min => VK_BLEND_OP_MIN,
        ShaderPreviewBlendOp.Max => VK_BLEND_OP_MAX,
        _ => VK_BLEND_OP_ADD
    };

    // -------------------------------------------------------------------------
    // Disposal
    // -------------------------------------------------------------------------

    public void DestroyBuffer(GpuBufferHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_buffers.Remove(handle.Id, out var resource))
        {
            return;
        }

        for (int i = 0; i < _boundVertexStreamCount; i++)
        {
            if (ReferenceEquals(_boundVertexStreams[i].Buffer, resource))
            {
                _boundVertexStreams[i] = default;
            }
        }
        if (ReferenceEquals(_boundIndexBuffer, resource))
        {
            _boundIndexBuffer = null;
            _boundIndexByteOffset = 0;
        }

        _ = _dev.DeviceWaitIdle(_context.Device);
        if (resource.Buffer != 0)
        {
            _dev.DestroyBuffer(_context.Device, resource.Buffer, null);
        }
        if (resource.Memory != 0)
        {
            _dev.FreeMemory(_context.Device, resource.Memory, null);
        }
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (_disposed || !handle.IsValid || !_graphicsPipelines.Remove(handle.Id, out var gp))
        {
            return;
        }

        if (ReferenceEquals(_activeGraphicsPipeline, gp))
        {
            _activeGraphicsPipeline = null;
        }
        _ = _dev.DeviceWaitIdle(_context.Device);
        foreach (ulong pipe in gp.CompiledVariants.Values)
        {
            if (pipe != 0) _dev.DestroyPipeline(_context.Device, pipe, null);
        }
        if (gp.PipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, gp.PipelineLayout, null);
        foreach (ulong dsl in gp.SetLayouts)
        {
            if (dsl != 0) _dev.DestroyDescriptorSetLayout(_context.Device, dsl, null);
        }
        foreach (var st in gp.Stages)
        {
            if (st.Module != 0) _dev.DestroyShaderModule(_context.Device, st.Module, null);
        }
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_textures.Remove(handle.Id, out var resource))
        {
            return;
        }

        _ = _dev.DeviceWaitIdle(_context.Device);
        DestroyTextureResource(resource);
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        WaitForCompute();
        if (_disposed || !handle.IsValid || !_samplers.Remove(handle.Id, out var resource))
        {
            return;
        }

        _ = _dev.DeviceWaitIdle(_context.Device);
        if (resource.Sampler != 0)
        {
            _dev.DestroySampler(_context.Device, resource.Sampler, null);
        }
    }

    private ulong GetOrCreateSubresourceAttachmentView(VkTextureResource tex, int arraySlice, int mipSlice)
    {
        if (arraySlice < 0 && mipSlice == 0)
        {
            return tex.AttachmentView;
        }
        if (mipSlice < 0 || mipSlice >= tex.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipSlice), mipSlice,
                $"Mip slice {mipSlice} is outside the texture mip range [0, {tex.Desc.MipLevels - 1}].");
        }
        if (arraySlice >= (int)tex.ArrayLayers)
        {
            throw new ArgumentOutOfRangeException(nameof(arraySlice), arraySlice,
                $"Array slice {arraySlice} is outside the texture array range [0, {tex.ArrayLayers - 1}].");
        }

        var key = (arraySlice, mipSlice);
        if (tex.SubresourceAttachmentViews != null && tex.SubresourceAttachmentViews.TryGetValue(key, out ulong cached))
        {
            return cached;
        }

        var identity = new VkComponentMapping
        {
            R = VK_COMPONENT_SWIZZLE_IDENTITY,
            G = VK_COMPONENT_SWIZZLE_IDENTITY,
            B = VK_COMPONENT_SWIZZLE_IDENTITY,
            A = VK_COMPONENT_SWIZZLE_IDENTITY
        };
        uint baseLayer = arraySlice >= 0 ? (uint)arraySlice : 0u;
        uint layerCount = arraySlice >= 0 ? 1u : tex.ArrayLayers;
        uint viewType = layerCount > 1 ? VK_IMAGE_VIEW_TYPE_2D_ARRAY : VK_IMAGE_VIEW_TYPE_2D;
        ulong view = CreateImageViewInternal(tex.Image, viewType, tex.Format.VkFormat, identity, tex.Format.AspectMask,
            (uint)mipSlice, 1u, baseLayer, layerCount);
        tex.SubresourceAttachmentViews ??= new Dictionary<(int ArraySlice, int MipSlice), ulong>();
        tex.SubresourceAttachmentViews[key] = view;
        return view;
    }

    private void DestroyTextureResource(VkTextureResource tex)
    {
        if (tex.SubresourceAttachmentViews != null)
        {
            foreach (ulong subView in tex.SubresourceAttachmentViews.Values)
            {
                if (subView != 0)
                {
                    _dev.DestroyImageView(_context.Device, subView, null);
                }
            }
            tex.SubresourceAttachmentViews.Clear();
        }
        if (tex.AttachmentView != 0 && tex.AttachmentView != tex.SampledView)
        {
            _dev.DestroyImageView(_context.Device, tex.AttachmentView, null);
        }
        if (tex.SampledView != 0)
        {
            _dev.DestroyImageView(_context.Device, tex.SampledView, null);
        }
        if (tex.Image != 0)
        {
            _dev.DestroyImage(_context.Device, tex.Image, null);
        }
        if (tex.Memory != 0)
        {
            _dev.FreeMemory(_context.Device, tex.Memory, null);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            using (_context.EnterScope())
            {
                _ = _dev.DeviceWaitIdle(_context.Device);
                WaitForCompute();
                _computeLane?.Dispose();
                ReleaseReadback();
                foreach (var recorder in _recorders) recorder.Dispose();

                foreach (var gp in _graphicsPipelines.Values)
                {
                    foreach (ulong pipe in gp.CompiledVariants.Values)
                    {
                        if (pipe != 0) _dev.DestroyPipeline(_context.Device, pipe, null);
                    }
                    if (gp.PipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, gp.PipelineLayout, null);
                    foreach (ulong dsl in gp.SetLayouts)
                    {
                        if (dsl != 0) _dev.DestroyDescriptorSetLayout(_context.Device, dsl, null);
                    }
                    foreach (var st in gp.Stages)
                    {
                        if (st.Module != 0) _dev.DestroyShaderModule(_context.Device, st.Module, null);
                    }
                }

                foreach (var cp in _computePipelines.Values)
                {
                    if (cp.Pipeline != 0) _dev.DestroyPipeline(_context.Device, cp.Pipeline, null);
                    if (cp.PipelineLayout != 0) _dev.DestroyPipelineLayout(_context.Device, cp.PipelineLayout, null);
                    foreach (ulong dsl in cp.SetLayouts)
                    {
                        if (dsl != 0) _dev.DestroyDescriptorSetLayout(_context.Device, dsl, null);
                    }
                    if (cp.Stage.Module != 0) _dev.DestroyShaderModule(_context.Device, cp.Stage.Module, null);
                }

                foreach (ulong rp in _renderPasses.Values)
                {
                    if (rp != 0) _dev.DestroyRenderPass(_context.Device, rp, null);
                }

                foreach (var s in _samplers.Values)
                {
                    if (s.Sampler != 0) _dev.DestroySampler(_context.Device, s.Sampler, null);
                }
                if (_defaultSampler != 0) _dev.DestroySampler(_context.Device, _defaultSampler, null);

                foreach (var tex in _textures.Values) DestroyTextureResource(tex);
                foreach (var dummy in _dummyTextures.Values) DestroyTextureResource(dummy);
                if (_dummyStorageTexture != null) DestroyTextureResource(_dummyStorageTexture);

                foreach (var args in _indirectBuffers.Values)
                {
                    _dev.DestroyBuffer(_context.Device, args.Buffer, null);
                    _dev.FreeMemory(_context.Device, args.Memory, null);
                }
                _indirectBuffers.Clear();
                foreach (var b in _buffers.Values)
                {
                    if (b.Buffer != 0) _dev.DestroyBuffer(_context.Device, b.Buffer, null);
                    if (b.Memory != 0) _dev.FreeMemory(_context.Device, b.Memory, null);
                }
                foreach (var cb in _computeBuffers.Values)
                {
                    if (cb.Buffer != 0) _dev.DestroyBuffer(_context.Device, cb.Buffer, null);
                    if (cb.Memory != 0) _dev.FreeMemory(_context.Device, cb.Memory, null);
                }
                foreach (var ab in _appendBuffers.Values)
                {
                    if (ab.CounterBuffer != 0) _dev.DestroyBuffer(_context.Device, ab.CounterBuffer, null);
                    if (ab.CounterMemory != 0) _dev.FreeMemory(_context.Device, ab.CounterMemory, null);
                    if (ab.DataBuffer != 0) _dev.DestroyBuffer(_context.Device, ab.DataBuffer, null);
                    if (ab.DataMemory != 0) _dev.FreeMemory(_context.Device, ab.DataMemory, null);
                }
                if (_dummyBuffer != 0) _dev.DestroyBuffer(_context.Device, _dummyBuffer, null);
                if (_dummyBufferMemory != 0) _dev.FreeMemory(_context.Device, _dummyBufferMemory, null);
            }
        }
        finally
        {
            _graphicsPipelines.Clear();
            _computePipelines.Clear();
            _renderPasses.Clear();
            _samplers.Clear();
            _textures.Clear();
            _dummyTextures.Clear();
            _dummyStorageTexture = null;
            _buffers.Clear();
            _computeBuffers.Clear();
            _appendBuffers.Clear();
            _context.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Resource Lookup Helpers & Internal Models
    // -------------------------------------------------------------------------

    private VkBufferResource GetBuffer(GpuBufferHandle handle) =>
        _buffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan buffer handle {handle.Id}.");

    private VkComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        _computeBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan compute buffer handle {handle.Id}.");

    private VkAppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        _appendBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan append buffer handle {handle.Id}.");

    private VkTextureResource GetTexture(GpuTextureHandle handle) =>
        _textures.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan texture handle {handle.Id}.");

    private VkSamplerResource GetSampler(GpuSamplerHandle handle) =>
        _samplers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan sampler handle {handle.Id}.");

    private VkGraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        _graphicsPipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan graphics pipeline handle {handle.Id}.");

    private VkComputePipelineResource GetComputePipeline(GpuComputePipelineHandle handle) =>
        _computePipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid Vulkan compute pipeline handle {handle.Id}.");

    private enum CpuUploadTransform
    {
        None,
        DecodeBcToBgra8,
        ExpandB5G6R5,
        ExpandB4G4R4A4
    }

    private enum VertexComponentKind
    {
        Float,
        SInt32,
        UInt32
    }

    private readonly record struct ResolvedVkFormat(
        uint VkFormat,
        uint AspectMask,
        bool IsDepth,
        bool HasStencil,
        bool IsCompressed,
        CpuUploadTransform UploadTransform);

    private readonly record struct BoundStructuredSource(
        GpuBufferHandle Buffer,
        GpuComputeBufferHandle ComputeBuffer,
        GpuAppendBufferHandle AppendBuffer)
    {
        internal static BoundStructuredSource FromBuffer(GpuBufferHandle handle) => new(handle, default, default);
        internal static BoundStructuredSource FromComputeBuffer(GpuComputeBufferHandle handle) => new(default, handle, default);
        internal static BoundStructuredSource FromAppendBuffer(GpuAppendBufferHandle handle) => new(default, default, handle);
    }

    private readonly record struct SpirVEntryPoint(uint ExecutionModel, string Name);

    private readonly record struct SpirVVertexInput(int Location, string Name, int ComponentCount, VertexComponentKind ComponentKind);

    private readonly record struct SpirVDescriptorBinding(
        int Set,
        int Binding,
        uint DescriptorType,
        int DescriptorCount,
        ShaderPreviewTextureDimension TextureDimension,
        string Name,
        bool IsRuntimeArray = false);

    private sealed record SpirVReflection(
        IReadOnlyList<SpirVEntryPoint> EntryPoints,
        IReadOnlyList<SpirVVertexInput> VertexInputs,
        IReadOnlyList<SpirVDescriptorBinding> DescriptorBindings,
        int OutputVertices);

    private sealed record CompiledSpirVStage(
        ShaderPreviewProgramKind ProgramKind,
        uint VkStageBit,
        ulong Module,
        string EntryPoint,
        SpirVReflection Reflection,
        ShaderPreviewStage? LegacyStage,
        bool Translated,
        bool FromDxbc);

    private sealed class MergedDescriptorBindingBuilder(
        int set,
        int binding,
        uint descriptorType,
        int descriptorCount,
        ShaderPreviewTextureDimension textureDimension,
        int associatedSamplerSlot)
    {
        public int Set { get; } = set;
        public int Binding { get; } = binding;
        public uint DescriptorType { get; } = descriptorType;
        public int SourceSlot { get; set; }
        public bool Strict { get; set; }
        public bool IsRuntimeArray { get; set; }
        public int DescriptorCount { get; set; } = descriptorCount;
        public uint StageFlags { get; set; }
        public ShaderPreviewTextureDimension TextureDimension { get; } = textureDimension;
        public List<ShaderPreviewProgramKind> Stages { get; } = new();
        public int AssociatedSamplerSlot { get; set; } = associatedSamplerSlot;
    }

    private sealed record MergedDescriptorBinding(
        int Set,
        int Binding,
        uint DescriptorType,
        int DescriptorCount,
        uint StageFlags,
        ShaderPreviewTextureDimension TextureDimension,
        ShaderPreviewProgramKind[] Stages,
        int AssociatedSamplerSlot,
        bool IsRuntimeArray,
        bool Strict,
        int SourceSlot);

    private sealed record MergedDescriptorSet(int SetIndex, MergedDescriptorBinding[] Bindings);

    private readonly struct RenderPassKey(uint[] colorFormats, uint depthFormat, uint sampleBits, bool clearColorOnLoad, bool clearDepthOnLoad)
        : IEquatable<RenderPassKey>
    {
        public readonly uint[] ColorFormats = colorFormats;
        public readonly uint DepthFormat = depthFormat;
        public readonly uint SampleBits = sampleBits;
        public readonly bool ClearColorOnLoad = clearColorOnLoad;
        public readonly bool ClearDepthOnLoad = clearDepthOnLoad;

        public bool Equals(RenderPassKey other)
        {
            if (DepthFormat != other.DepthFormat ||
                SampleBits != other.SampleBits ||
                ClearColorOnLoad != other.ClearColorOnLoad ||
                ClearDepthOnLoad != other.ClearDepthOnLoad ||
                ColorFormats.Length != other.ColorFormats.Length)
            {
                return false;
            }
            for (int i = 0; i < ColorFormats.Length; i++)
            {
                if (ColorFormats[i] != other.ColorFormats[i]) return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is RenderPassKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(DepthFormat);
            hc.Add(SampleBits);
            hc.Add(ClearColorOnLoad);
            hc.Add(ClearDepthOnLoad);
            foreach (uint fmt in ColorFormats) hc.Add(fmt);
            return hc.ToHashCode();
        }
    }

    private readonly record struct GraphicsPipelineVariantKey(RenderPassKey RenderPassKey, PreviewPrimitiveTopology Topology);

    private sealed class VkBufferResource(ulong buffer, ulong memory, PreviewBufferKind kind, int byteSize, ulong allocatedSize, int structureStride, bool mutable, uint usage)
    {
        public ulong Buffer { get; set; } = buffer;
        public ulong Memory { get; set; } = memory;
        public PreviewBufferKind Kind { get; } = kind;
        public int ByteSize { get; set; } = byteSize;
        public ulong AllocatedSize { get; set; } = allocatedSize;
        public int StructureStride { get; } = structureStride;
        public bool Mutable { get; } = mutable;
        public uint Usage { get; } = usage;
    }

    private sealed record VkComputeBufferResource(ulong Buffer, ulong Memory, int ElementCount, int ElementStride, int ByteSize);

    private sealed record VkAppendBufferResource(ulong DataBuffer, ulong DataMemory, ulong CounterBuffer, ulong CounterMemory, int Capacity, int ElementStride);

    private sealed class VkTextureResource(
        ulong image,
        ulong memory,
        ulong sampledView,
        ulong attachmentView,
        PreviewTextureDesc desc,
        ResolvedVkFormat format,
        uint arrayLayers,
        uint depth,
        uint sampleCountBits,
        uint usage)
    {
        public ulong Image { get; } = image;
        public ulong Memory { get; } = memory;
        public ulong SampledView { get; } = sampledView;
        public ulong AttachmentView { get; } = attachmentView;
        public PreviewTextureDesc Desc { get; } = desc;
        public ResolvedVkFormat Format { get; } = format;
        public uint ArrayLayers { get; } = arrayLayers;
        public uint Depth { get; } = depth;
        public uint SampleCountBits { get; } = sampleCountBits;
        public uint Usage { get; } = usage;
        public uint CurrentLayout { get; set; } = VK_IMAGE_LAYOUT_UNDEFINED;
        public Dictionary<(int ArraySlice, int MipSlice), ulong>? SubresourceAttachmentViews { get; set; }
    }

    private sealed record VkSamplerResource(ulong Sampler, PreviewSamplerDesc Desc);

    private readonly record struct BoundVertexStream(VkBufferResource? Buffer, int Stride, int Offset);
    private readonly record struct BoundConstantBuffer(GpuBufferHandle Handle, int ByteOffset, int ByteSize);

    private sealed class VkGraphicsPipelineResource(
        PreviewGraphicsPipelineDesc desc,
        IReadOnlyList<CompiledSpirVStage> stages,
        IReadOnlyList<MergedDescriptorSet> descriptorSets,
        ulong[] setLayouts,
        ulong pipelineLayout,
        VkVertexInputBindingDescription[] vertexBindings,
        VkVertexInputAttributeDescription[] vertexAttributes,
        int patchControlPoints)
    {
        public PreviewGraphicsPipelineDesc Desc { get; } = desc;
        public IReadOnlyList<CompiledSpirVStage> Stages { get; } = stages;
        public IReadOnlyList<MergedDescriptorSet> DescriptorSets { get; } = descriptorSets;
        public ulong[] SetLayouts { get; } = setLayouts;
        public ulong PipelineLayout { get; } = pipelineLayout;
        public VkVertexInputBindingDescription[] VertexBindings { get; } = vertexBindings;
        public VkVertexInputAttributeDescription[] VertexAttributes { get; } = vertexAttributes;
        public int PatchControlPoints { get; } = patchControlPoints;
        public Dictionary<GraphicsPipelineVariantKey, ulong> CompiledVariants { get; } = new();
    }

    private sealed record VkComputePipelineResource(
        PreviewComputePipelineDesc Desc,
        CompiledSpirVStage Stage,
        IReadOnlyList<MergedDescriptorSet> DescriptorSets,
        ulong[] SetLayouts,
        ulong PipelineLayout,
        ulong Pipeline);
}
