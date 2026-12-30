using System;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) =>
        RegisterGraphicsPipeline(_pipelines.CreateGraphicsPipeline(desc));

    public GpuGraphicsPipelineHandle CreatePretranslatedGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc,
        byte[] vertexSpirV,
        byte[] pixelSpirV,
        int runtimeTextureCount = 0) =>
        CreatePretranslatedDxbcGraphicsPipeline(desc, vertexSpirV, pixelSpirV, runtimeTextureCount);

    internal GpuGraphicsPipelineHandle CreatePretranslatedDxbcGraphicsPipeline(
        PreviewGraphicsPipelineDesc desc,
        byte[] vertexSpirV,
        byte[] fragmentSpirV,
        int runtimeTextureCount) =>
        RegisterGraphicsPipeline(_pipelines.CreatePretranslatedDxbcGraphicsPipeline(desc, vertexSpirV, fragmentSpirV, runtimeTextureCount));

    private GpuGraphicsPipelineHandle RegisterGraphicsPipeline(VkGraphicsPipelineResource resource)
    {
        int id = _resources.NextHandleId++;
        _resources.GraphicsPipelines.Add(id, resource);
        return new GpuGraphicsPipelineHandle(id);
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        var resource = _pipelines.CreateComputePipeline(desc);
        int id = _resources.NextHandleId++;
        _resources.ComputePipelines.Add(id, resource);
        return new GpuComputePipelineHandle(id);
    }

    internal string GetGraphicsPipelineSpecializationCacheKey(GpuGraphicsPipelineHandle handle)
    {
        var pipe = _resources.GetGraphicsPipeline(handle);
        return pipe.Specialization.Key;
    }

    internal string GetComputePipelineSpecializationCacheKey(GpuComputePipelineHandle handle)
    {
        var pipe = _resources.GetComputePipeline(handle);
        return pipe.Stage.Specialization.CanonicalKey;
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.GraphicsPipelines.Remove(handle.Id, out var gp))
        {
            return;
        }

        if (ReferenceEquals(_activeGraphicsPipeline, gp))
        {
            _activeGraphicsPipeline = null;
        }
        gp.DetachSharedHandlesForRetirement();
        _retirement.Enqueue(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.GraphicsPipeline,
            LastUsedBatchSeq = _batch.IsOpen ? _batch.Sequence : (_batch.Sequence > 0 ? _batch.Sequence - 1 : 0),
            GraphicsPipeline = gp
        });
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        if (_disposed || !handle.IsValid || !_resources.ComputePipelines.Remove(handle.Id, out var cp))
        {
            return;
        }
        if (cp.IsUsedByCompute(_compute.PendingBufferSequence))
        {
            WaitForCompute();
        }

        if (ReferenceEquals(_activeComputePipeline, cp))
        {
            _activeComputePipeline = null;
        }
        cp.DetachSharedHandlesForRetirement();
        _retirement.Enqueue(new DeferredDestroyEntry
        {
            Kind = DeferredDestroyKind.ComputePipeline,
            LastUsedBatchSeq = _batch.IsOpen ? _batch.Sequence : (_batch.Sequence > 0 ? _batch.Sequence - 1 : 0),
            ComputePipeline = cp
        });
    }
}
