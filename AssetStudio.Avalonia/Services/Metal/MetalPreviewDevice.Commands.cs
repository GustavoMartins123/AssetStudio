using System;
using System.IO;
using static AssetStudio.Avalonia.Services.MetalNative;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class MetalPreviewDevice
{
    private nint Function(MetalStageSource source)
    {
        var options = Descriptor("MTLCompileOptions");
        Set(options, "setLanguageVersion:", (2 << 16) | 3);
        SetFlag(options, Sel("setFastMathEnabled:"), 0);
        var library = Compile(device, "newLibraryWithSource:options:error:", String(source.Source.Text), options);
        try
        {
            var function = Required(Get(library, "newFunctionWithName:", String(source.Source.EntryPoint)), source.Source.EntryPoint);
            return Get(function, "autorelease");
        }
        finally { Release(library); }
    }

    public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
    {
        using var pool = EnterContextScope();
        if (desc.NativeCompute != null) throw Unsupported("precompiled compute stages");
        var stage = MetalStageSource.Select(desc.Kernel.Stage, ShaderPreviewProgramKind.Compute, desc.SpecializationConstants);
        var size = stage.Query.Interface.WorkgroupSize;
        if (size.Length != 3 || size[0] == 0 || size[1] == 0 || size[2] == 0)
            throw new InvalidDataException("Missing Metal workgroup dimensions.");
        var pipeline = Compile(device, "newComputePipelineStateWithFunction:error:", Function(stage));
        try
        {
            if (checked((ulong)size[0] * size[1] * size[2]) > (ulong)Get(pipeline, "maxTotalThreadsPerThreadgroup") ||
                Get(pipeline, "staticThreadgroupMemoryLength") > Get(device, "maxThreadgroupMemoryLength"))
                throw Unsupported("threadgroup size or shared memory on this adapter");
            compute.Add(checked(++sequence), new(pipeline, stage));
            return new(sequence);
        }
        catch { Release(pipeline); throw; }
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle pipeline)
    {
        if (compute.Remove(pipeline.Id, out var item)) Release(item.Pipeline);
    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ)
    {
        using var pool = EnterContextScope();
        var state = compute[currentCompute.Id];
        var threads = state.Stage.Query.Interface.WorkgroupSize;
        if (groupsX == 0 || groupsY == 0 || groupsZ == 0) throw new ArgumentOutOfRangeException(nameof(groupsX));
        _ = checked((ulong)groupsX * groupsY * groupsZ * threads[0] * threads[1] * threads[2]);
        var command = Commands();
        var encoder = Required(Get(command, "computeCommandEncoder"), "compute encoder");
        Set(encoder, "setComputePipelineState:", state.Pipeline);
        Apply(encoder, state.Stage);
        DispatchGroups(encoder, Sel("dispatchThreadgroups:threadsPerThreadgroup:"),
            new(groupsX, groupsY, groupsZ), new(threads[0], threads[1], threads[2]));
        Complete(command, encoder);
    }

    public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
    {
        using var pool = EnterContextScope();
        var plan = MetalProgramPlan.Create(desc);
        var pipeline = Descriptor("MTLRenderPipelineDescriptor");
        Set(pipeline, "setVertexFunction:", Function(plan.Vertex));
        Set(pipeline, "setFragmentFunction:", Function(plan.Fragment));
        foreach (int slot in plan.Colors.Locations)
            Set(Item(pipeline, "colorAttachments", slot), "setPixelFormat:", 70);
        if (desc.VertexAttributes.Count != 0)
        {
            var layout = Descriptor("MTLVertexDescriptor");
            foreach (var item in desc.VertexAttributes)
            {
                if (item.Location is not int location || location is < 0 or >= 31 ||
                    item.Format != PreviewVertexAttributeFormat.Float || item.ComponentCount is < 1 or > 4 ||
                    item.InputSlot != 0 || item.ByteOffset < 0 || item.ByteOffset > desc.VertexStride - item.ComponentCount * 4)
                    throw Unsupported("non-float, unlocated or split vertex attribute");
                var attr = Item(layout, "attributes", location);
                Set(attr, "setBufferIndex:", plan.VertexBuffer);
                Set(attr, "setOffset:", item.ByteOffset);
                Set(attr, "setFormat:", 27 + item.ComponentCount);
            }
            Set(Item(layout, "layouts", plan.VertexBuffer), "setStride:", desc.VertexStride);
            Set(pipeline, "setVertexDescriptor:", layout);
        }
        nint depth = 0, state = 0;
        try
        {
            if (plan.Depth)
            {
                Set(pipeline, "setDepthAttachmentPixelFormat:", 252);
                var d = Descriptor("MTLDepthStencilDescriptor");
                SetFlag(d, Sel("setDepthWriteEnabled:"), desc.State.ZWrite ? (byte)1 : (byte)0);
                Set(d, "setDepthCompareFunction:", desc.State.ZTest == ShaderPreviewDepth.Off ? 7 : (int)desc.State.ZTest - 1);
                depth = Required(Get(device, "newDepthStencilStateWithDescriptor:", d), "depth state");
            }
            state = Compile(device, "newRenderPipelineStateWithDescriptor:error:", pipeline);
            graphics.Add(checked(++sequence), new(state, depth, plan));
            return new(sequence);
        }
        catch { Release(state); Release(depth); throw; }
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline)
    {
        if (graphics.Remove(pipeline.Id, out var item)) { Release(item.Pipeline); Release(item.Depth); }
    }

    public void SetRenderPass(PreviewRenderPassDesc pass)
    {
        if (pass.ViewportX != 0 || pass.ViewportY != 0 || pass.RenderTargetArraySlice > 0 ||
            pass.RenderTargetMipSlice != 0 || pass.AppendTarget.IsValid)
            throw Unsupported("cropped, layered or append passes");
        this.pass = pass;
    }

    public void SetTopology(PreviewPrimitiveTopology topology)
    {
        if (topology != PreviewPrimitiveTopology.TriangleList) throw Unsupported(topology.ToString());
    }

    public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology)
    {
        SetTopology(topology);
        vertices = vertexBuffer;
        indices = indexBuffer;
        stride = vertexStride;
    }

    private nint Attachment(GpuTextureHandle handle, PreviewTextureFormat format)
    {
        if (!objects.TryGetValue(handle.Id, out var resource) || resource.Texture.Width != pass.ViewportWidth ||
            resource.Texture.Height != pass.ViewportHeight || resource.Texture.Format != format || resource.Texture.Srgb)
            throw new InvalidDataException("Metal pass texture is missing or incompatible with the viewport.");
        return resource.Object;
    }

    private nint RenderDescriptor(MetalProgramPlan plan)
    {
        var d = Descriptor("MTLRenderPassDescriptor");
        foreach (int slot in plan.Colors.Locations)
        {
            var handle = slot switch
            {
                0 => pass.ColorTarget,
                1 => pass.SecondaryColorTarget,
                _ when pass.AdditionalColorTargets is { } targets && targets.Count > slot - 2 => targets[slot - 2],
                _ => throw new InvalidDataException($"Missing Metal color target {slot}.")
            };
            Attach(Item(d, "colorAttachments", slot), Attachment(handle, PreviewTextureFormat.Rgba8Unorm), false);
        }
        if (plan.Depth) Attach(Get(d, "depthAttachment"), Attachment(pass.DepthTarget, PreviewTextureFormat.Depth32Float), false);
        return d;
    }

    public void DrawIndexed(int indexCount, int startIndex = 0) => Draw(indexCount, startIndex, true);
    public void DrawVertices(int vertexCount) => Draw(vertexCount, 0, false);

    private void Draw(int count, int start, bool indexed)
    {
        using var pool = EnterContextScope();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        var state = graphics[pass.Pipeline.Id];
        var plan = state.Plan;
        var desc = plan.Description;
        if (indexed && checked((start + count) * sizeof(uint)) > objects[indices.Id].Bytes)
            throw new InvalidDataException("Metal index range exceeds the bound buffer.");
        if (desc.VertexAttributes.Count > 0 && (stride != desc.VertexStride || !vertices.IsValid ||
            !indexed && checked(count * stride) > objects[vertices.Id].Bytes))
            throw new InvalidDataException("Metal vertex range or stride does not match the pipeline.");
        var command = Commands();
        var encoder = Required(Get(command, "renderCommandEncoderWithDescriptor:", RenderDescriptor(plan)), "render encoder");
        Set(encoder, "setRenderPipelineState:", state.Pipeline);
        if (state.Depth != 0) Set(encoder, "setDepthStencilState:", state.Depth);
        Set(encoder, "setCullMode:", (int)desc.State.Cull - 1);
        Set(encoder, "setFrontFacingWinding:", desc.FrontCounterClockwise ? 1 : 0);
        if (desc.VertexAttributes.Count > 0)
            Set(encoder, "setVertexBuffer:offset:atIndex:", objects[vertices.Id].Object, 0, plan.VertexBuffer);
        Apply(encoder, plan.Vertex);
        Apply(encoder, plan.Fragment);
        if (indexed)
            MetalNative.DrawIndexed(encoder, Sel("drawIndexedPrimitives:indexCount:indexType:indexBuffer:indexBufferOffset:"),
                3, count, 1, objects[indices.Id].Object, checked(start * sizeof(uint)));
        else
            Set(encoder, "drawPrimitives:vertexStart:vertexCount:", 3, 0, count);
        Complete(command, encoder);
    }
}
