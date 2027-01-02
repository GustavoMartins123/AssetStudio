using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Cross-platform native Vulkan 1.1+ offscreen <see cref="IShaderPreviewDevice"/> implementation
/// with zero-conversion SPIR-V shader execution via <c>vkCreateShaderModule</c>, deterministic
/// off-frame DXBC/GLSL translation, batched command recording with render-pass coalescing,
/// real capability-gated bindless descriptor indexing, and Multi-Draw Indirect.
/// </summary>
internal sealed unsafe partial class VulkanPreviewDevice : IShaderPreviewDevice, IPreviewSurfaceRecorder
{
    private const int DummyBufferBytes = 65536;

    private readonly IShaderArtifactShareHub _artifactHub;
    private readonly VulkanShaderTranslator _translator;
    private readonly VulkanShaderTargetProfile _shaderTargetProfile;
    private readonly VulkanContext _context;
    private readonly DeviceDispatch _dev;
    internal string AdapterName => _caps.DeviceName;
    internal uint MaxUniformBufferRange => _limits.MaxUniformBufferRange;

    internal GpuFrameProfiler? ActiveProfiler
    {
        get => _context.ActiveProfiler;
        set => _context.ActiveProfiler = value;
    }

    private readonly VkPhysicalDeviceLimits _limits;
    private readonly VulkanContextCapabilities _caps;
    private readonly VulkanDeviceResources _resources = new();
    private readonly VulkanDescriptorWorkspace _descriptors = new();
    private readonly VulkanRenderPassState _passState = new();
    private readonly VulkanReadbackBuffer _readback = new();
    private readonly VulkanReadbackBuffer _computeReadback = new();
    private readonly VulkanReadbackBuffer _appendCounterReadback = new();
    private long _managedFallbackBufferBytes;
    internal void AdjustManagedFallbackBufferBytes(long delta)
    {
        if (delta == 0L) return;
        long updated = Interlocked.Add(ref _managedFallbackBufferBytes, delta);
        if (updated < 0L)
        {
            Interlocked.CompareExchange(ref _managedFallbackBufferBytes, 0L, updated);
        }
    }

    private readonly VulkanCommandBatch _batch;
    private readonly VulkanComputeSubmission _compute;
    private readonly VulkanImageBarriers _barriers;
    private readonly VulkanResourceRetirement _retirement;
    private readonly VulkanRenderTargetCache _targets;
    private readonly VulkanTextureFormats _formats;
    private readonly VulkanPipelineLayouts _layouts;
    private readonly VulkanPipelineLibrary _pipelines;
    private readonly VulkanUploadRing _uploads;
    private readonly VulkanTexelBufferViewCache _texelBufferViews;
    private readonly VulkanPersistentDescriptorCache _persistentDescriptors;
    private readonly VulkanGlobalBindlessHeap? _globalBindlessHeap;
    private bool _disposed;

    internal bool IsDisposed => _disposed;
    internal VulkanGlobalBindlessHeap? GlobalBindlessHeap => _globalBindlessHeap;

    public long QueryAllocatedDeviceBytes() => _disposed ? 0L : _context.AllocatedMemoryBytes;

    public string BackendName { get; }
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Vulkan;
    public PreviewDeviceCapabilities Capabilities { get; }
    internal VulkanContextCapabilities ContextCapabilities => _caps;
    internal bool AsyncCullingEnabled { get; }
    internal VulkanZeroCopyCapabilities ZeroCopyCapabilities => _context.ZeroCopyCapabilities;
    internal VulkanShaderTargetProfile ShaderTargetProfile => _shaderTargetProfile;
    internal VulkanShaderTranslator ShaderTranslator => _translator;

    internal VulkanPreviewDevice() : this(new VulkanContextOptions(ForceSoftware: null))
    {
    }

    internal VulkanPreviewDevice(bool? forceSoftware) : this(new VulkanContextOptions(ForceSoftware: forceSoftware))
    {
    }

    internal VulkanPreviewDevice(VulkanContextOptions options)
    {
        _context = VulkanContext.Create(options);
        try
        {
            _recorderPoolsBySlot = CreateRecorderPools(_context.CommandSlotCount);
            _dev = _context.Api;
            _caps = _context.Capabilities;
            if (options.AsyncCulling && (!_caps.AsyncCompute || !_context.UsesTimelineSync || _caps.IsSoftwareRenderer))
                throw new NotSupportedException("Asynchronous Vulkan culling requires a hardware compute queue and timeline semaphores.");
            AsyncCullingEnabled = options.AsyncCulling;
            _batch = new VulkanCommandBatch(_context);
            _compute = new VulkanComputeSubmission(_context);
            _barriers = new VulkanImageBarriers(_dev);
            _retirement = new VulkanResourceRetirement(_context, _batch)
            {
                OnFreeBindlessSet = UnregisterPersistentBindlessSet
            };
            _targets = new VulkanRenderTargetCache(_context, _retirement);
            _formats = new VulkanTextureFormats(_caps);
            _uploads = new VulkanUploadRing(_context, _retirement);
            VkPhysicalDeviceProperties physProps = default;
            _context.InstanceApi.GetPhysicalDeviceProperties(_context.PhysicalDevice, &physProps);
            _limits = physProps.Limits;
            VkPhysicalDeviceFeatures supportedFeatures = default;
            _context.InstanceApi.GetPhysicalDeviceFeatures(_context.PhysicalDevice, &supportedFeatures);
            _uboOffsetAlignment = Math.Max(16UL, physProps.Limits.MinUniformBufferOffsetAlignment);
            int uboAlignment = checked((int)_uboOffsetAlignment);

            _artifactHub = options.ArtifactShareHub ?? ShaderArtifactShareHub.Default;
            _shaderTargetProfile = VulkanShaderTargetProfile.FromCapabilities(_caps, supportedFeatures.ImageCubeArray != 0);
            _translator = new VulkanShaderTranslator(_shaderTargetProfile, _artifactHub);

            BackendName = $"Vulkan {_caps.ApiMajor}.{_caps.ApiMinor}";
            Capabilities = new PreviewDeviceCapabilities(
                SupportsCompute: _caps.SupportsCompute,
                SupportsAppendBuffer: _caps.SupportsFragmentStoresAndAtomics,
                SupportsVertexRenderTargetArrayIndex: _caps.SupportsShaderOutputLayer,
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
                SupportsIndirectDrawing: true,
                SupportsIndex16: true,
                SupportsIndexBufferOffset: true,
                MaxMultiDrawIndirectCount: _caps.MaxDrawIndirectCount,
                MaxBindlessTextures: _caps.MaxBindlessTextures,
                SupportsIndirectCount: _caps.DrawIndirectCount,
                SupportsAsyncCompute: _caps.AsyncCompute,
                SupportsParallelRecording: true,
                SupportsPartiallyBoundDescriptors: _caps.SupportsPartiallyBoundDescriptors,
                SupportsUpdateAfterBindDescriptors: _caps.SupportsUpdateAfterBindSampledImages,
                SupportsVariableDescriptorCount: _caps.SupportsVariableDescriptorCount,
                SupportsZeroCopyPresentation: _caps.SupportsZeroCopyPresentation,
                ZeroCopyHandleType: _caps.ZeroCopyHandleType,
                SupportsZeroCopyExternalSemaphores: _caps.SupportsZeroCopyExternalSemaphores,
                SupportsEtc2: _caps.SupportsTextureCompressionEtc2,
                SupportsAstcLdr: _caps.SupportsTextureCompressionAstcLdr,
                MaxTexture2DDimension: (int)Math.Min(int.MaxValue, _limits.MaxImageDimension2D))
            {
                SupportsDrawIndirectFirstInstance = _caps.DrawIndirectFirstInstance,
                SupportsBufferRangeUpdate = true,
                SupportsNativeTexelBuffers = _dev.CreateBufferView != null && _dev.DestroyBufferView != null,
                SupportsPushConstants = _caps.MaxPushConstantsSize > 0u && _dev.CmdPushConstants != null,
                SupportsGlobalBindlessHeap = _caps.BindlessTextures && _caps.SupportsPartiallyBoundDescriptors && _caps.SupportsUpdateAfterBindSampledImages && _caps.MaxBindlessTextures > 0,
                SupportsDynamicRendering = _caps.SupportsDynamicRendering && _dev.CmdBeginRendering != null && _dev.CmdEndRendering != null,
                SupportsSynchronization2 = _caps.SupportsSynchronization2 && _dev.CmdPipelineBarrier2 != null && _dev.QueueSubmit2 != null,
                SupportsTimelineSemaphore = _caps.SupportsTimelineSemaphore && _dev.WaitSemaphores != null && _dev.SignalSemaphore != null && _dev.GetSemaphoreCounterValue != null,
                SupportsDedicatedAsyncCompute = _caps.HasDedicatedComputeFamily && _context.AsyncComputeQueue != 0,
                SupportsDedicatedTransferQueue = _caps.HasDedicatedTransferFamily && _context.HasDedicatedTransferQueue,
                SupportsExtendedDynamicState = _caps.SupportsExtendedDynamicState && _dev.CmdSetCullMode != null && _dev.CmdSetFrontFace != null && _dev.CmdSetPrimitiveTopology != null
            };

            _persistentDescriptors = new VulkanPersistentDescriptorCache(_context, IsBatchSequenceInUse);
            _texelBufferViews = new VulkanTexelBufferViewCache(
                _context,
                _limits.MinTexelBufferOffsetAlignment,
                IsBatchSequenceInUse,
                (view, retireSeq) => _persistentDescriptors.InvalidateTexelView(view, retireSeq));
            _uploads.SetChunkBufferDestroyedCallback(buf =>
            {
                _texelBufferViews.InvalidateBuffer(buf, 0UL);
                _persistentDescriptors.InvalidateBuffer(buf, 0UL);
                InvalidatePersistentBindlessBuffer(buf);
            });
            _uploads.SetChunkRewoundCallback(buf =>
            {
                _texelBufferViews.InvalidateBuffer(buf, 0UL);
                _persistentDescriptors.RewindBuffer(buf);
                InvalidatePersistentBindlessBuffer(buf);
            });
            var reflector = new VulkanSpirVReflector(_shaderTargetProfile.MaxSpirVVersion, _limits,
                _caps.SupportsUpdateAfterBindSampledImages, Capabilities, _artifactHub);
            _layouts = new VulkanPipelineLayouts(_context, _caps, _limits);
            _pipelines = new VulkanPipelineLibrary(_context, _caps, _shaderTargetProfile, _translator,
                reflector, _layouts, _formats, _targets, _artifactHub)
            {
                UseClassicRenderPasses = options.UseClassicRenderPasses
            };

            _context.OnSlotCompleted = OnContextSlotCompleted;
            _context.MemoryAllocator.SetRecoveryHooks(PollDeferredDestructionsForRecovery, TrimForOomRecovery);

            using (_context.EnterScope())
            {
                if (Capabilities.SupportsGlobalBindlessHeap)
                {
                    _globalBindlessHeap = new VulkanGlobalBindlessHeap(_context, _caps, _limits);
                }
                InitializeFallbackResources();
            }
        }
        catch (Exception initializationError)
        {
            try
            {
                if (_pipelines != null)
                {
                    Dispose();
                }
                else
                {
                    // No device-owned commands or heap exist before the pipeline
                    // library is constructed. The context still owns native handles.
                    try
                    {
                        _texelBufferViews?.Dispose();
                        _persistentDescriptors?.Dispose();
                    }
                    finally
                    {
                        _context.Dispose();
                    }
                }
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("Vulkan device initialization and cleanup failed.", initializationError, cleanupError);
            }
            throw;
        }
    }

    internal static bool IsAvailable() => VulkanContext.IsAvailable(out _);

    internal static bool IsAvailable(out string? reason, bool? forceSoftware = null) =>
        VulkanContext.IsAvailable(out reason, forceSoftware);

    public IDisposable EnterContextScope() => _context.EnterScope();
    internal VulkanContext.PresentationScope EnterPresentationScope() => _context.EnterPresentationScope();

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
        if (!_caps.SupportsShaderOutputLayer)
        {
            throw new NotSupportedException(
                "Vulkan device does not support vertex/domain shader SV_RenderTargetArrayIndex (shaderOutputLayer / VK_EXT_shader_viewport_index_layer).");
        }
    }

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
        _resources.DefaultSampler = sampler;

        _context.CreateBufferSuballocated(
            DummyBufferBytes,
            VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_VERTEX_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT | VK_BUFFER_USAGE_UNIFORM_TEXEL_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_TEXEL_BUFFER_BIT,
            VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT,
            out _resources.DummyBuffer,
            out _resources.DummyBufferAlloc);
        new Span<byte>(_resources.DummyBufferAlloc.MappedPtr, DummyBufferBytes).Clear();

        byte[] whitePixel = [255, 255, 255, 255];
        byte[] cubeWhite = new byte[6 * 4];
        for (int i = 0; i < cubeWhite.Length; i++) cubeWhite[i] = 255;

        _resources.DummyTextures[ShaderPreviewTextureDimension.Texture2D] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            whitePixel,
            default);
        _resources.DummyTextures[ShaderPreviewTextureDimension.Texture2DArray] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture2DArray, ArraySize: 1),
            whitePixel,
            default);
        _resources.DummyTextures[ShaderPreviewTextureDimension.Cube] = CreateTextureResourceInternal(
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
            _resources.DummyTextures[ShaderPreviewTextureDimension.TextureCubeArray] = CreateTextureResourceInternal(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.TextureCubeArray, ArraySize: 6),
                cubeWhite,
                cubeSubs);
        }
        _resources.DummyTextures[ShaderPreviewTextureDimension.Texture3D] = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 1),
            whitePixel,
            default);

        _resources.DummyStorageTexture = CreateTextureResourceInternal(
            new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess),
            whitePixel,
            default);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        List<Exception>? failures = null;
        void RunCleanup(Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        GpuFrameProfiler? activeProfiler = null;
        try
        {
            IDisposable? scope = null;
            try
            {
                scope = _context.EnterScope();
                RunCleanup(_batch.Abandon);
                _context.OnSlotCompleted = null;
                activeProfiler = _context.ActiveProfiler;
                _context.ActiveProfiler = null;
                RunCleanup(_context.WaitIdleForDisposal);
                if (activeProfiler is VulkanFrameProfiler vkProfiler)
                {
                    RunCleanup(vkProfiler.ReleaseBeforeDeviceDispose);
                }
                RunCleanup(_compute.ReleaseAfterDeviceIdle);
                RunCleanup(ReleaseReadback);
                RunCleanup(_targets.ReleaseFramebuffers);
                RunCleanup(_targets.ReleaseTempTexturePool);
                foreach (var slot in _asyncReadbacks)
                {
                    var currentSlot = slot;
                    RunCleanup(() => ReleaseReadbackSlot(currentSlot));
                }
                foreach (var pool in _recorderPoolsBySlot)
                {
                    foreach (var recorders in pool.Batches)
                    {
                        foreach (var recorder in recorders)
                        {
                            var currentRecorder = recorder;
                            RunCleanup(currentRecorder.ReleaseAfterDeviceIdle);
                        }
                    }
                    pool.Batches.Clear();
                }
                RunCleanup(() => _retirement.Drain(forceAll: true));
                _texturesWithPendingClear.Clear();
                if (_persistentDescriptors != null) RunCleanup(_persistentDescriptors.Dispose);
                if (_texelBufferViews != null) RunCleanup(_texelBufferViews.Dispose);
                if (_globalBindlessHeap != null) RunCleanup(_globalBindlessHeap.Dispose);
                RunCleanup(_uploads.Release);
                foreach (var entry in _deferredDestroyTextures)
                {
                    var currentTexture = entry.Texture;
                    RunCleanup(() => _retirement.DestroyTextureResource(currentTexture));
                }
                _deferredDestroyTextures.Clear();
                RunCleanup(() =>
                {
                    foreach (var gp in _resources.GraphicsPipelines.Values) gp.DetachSharedHandlesForRetirement();
                    foreach (var cp in _resources.ComputePipelines.Values) cp.DetachSharedHandlesForRetirement();
                    _resources.ReleasePipelines(_retirement);
                });
                RunCleanup(_pipelines.DisposeSharedPipelines);
                RunCleanup(_layouts.DisposeSharedResources);
                RunCleanup(_pipelines.DisposeSharedShaderModules);
                RunCleanup(_targets.ReleaseRenderPasses);
                RunCleanup(() => _resources.ReleaseImagesAndBuffers(_context, _retirement));
            }
            finally
            {
                scope?.Dispose();
            }
        }
        catch (Exception ex)
        {
            (failures ??= []).Add(ex);
        }
        finally
        {
            _context.OnSlotCompleted = null;
            _context.ActiveProfiler = null;
            RunCleanup(_translator.ClearCache);
            try
            {
                _context.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
            if (!ReferenceEquals(_artifactHub, _context.PipelineDiskHub))
            {
                RunCleanup(_artifactHub.FlushDiskCache);
            }
        }

        if (failures != null)
        {
            throw new AggregateException(failures);
        }
    }
}
