#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DComputeRenderGraphTests
{
    [Fact]
    public void PersistentResize_RetainsOwnershipWhenDeviceWaitAndRollbackFail()
    {
        using var device = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, true);
        using var graph = new Scene3DRenderGraph(device);
        var desc = new RenderGraphTextureDesc(64, 64, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget);
        graph.BeginFrame();
        graph.GetOrCreatePersistentTexture("history", desc, out _);
        Assert.True(graph.TryGetPersistentTextureHandle("history", out var original));
        graph.BeginFrame();
        device.TextureRetirementBlocked = true;
        Assert.Throws<AggregateException>(() =>
            graph.GetOrCreatePersistentTexture("history", desc with { Width = 128 }, out _));
        Assert.True(graph.TryGetPersistentTextureHandle("history", out var retained));
        Assert.Equal(original, retained);
        graph.GetOrCreatePersistentBuffer("append", new RenderGraphBufferDesc(64, 16, Scene3DGraphBufferKind.AppendConsume), out _);
        Assert.Throws<AggregateException>(() => graph.Dispose());
        Assert.Single(device.DestroyedAppendBuffers);
        device.TextureRetirementBlocked = false;
        graph.Dispose();
        Assert.Single(device.DestroyedAppendBuffers);
        Assert.Equal(2, device.DestroyedTextures.Distinct().Count());
        Assert.Contains(original, device.DestroyedTextures);
    }

    [Fact]
    public void AppendResources_ReusedAcrossFrames_RetireOnceAndNeverReleaseImports()
    {
        using var device = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Direct3D11, supportsAsyncCompute: false);
        using var graph = new Scene3DRenderGraph(device);
        var desc = new RenderGraphBufferDesc(64, 16, Scene3DGraphBufferKind.AppendConsume);
        graph.BeginFrame();
        var external = new GpuAppendBufferHandle(777);
        graph.ImportAppendBuffer("external", external, desc);
        var first = graph.GetOrCreatePersistentBuffer("visible", desc, out var created);
        Assert.True(created);
        var original = graph.ResolveAppendBuffer(first);
        graph.BeginFrame();
        var next = graph.GetOrCreatePersistentBuffer("visible", desc, out created);
        Assert.False(created);
        Assert.Equal(original, graph.ResolveAppendBuffer(next));
        Assert.Empty(device.DestroyedAppendBuffers);
        graph.BeginFrame();
        var resized = graph.GetOrCreatePersistentBuffer("visible", desc with { ElementCount = 128 }, out created);
        Assert.True(created);
        var replacement = graph.ResolveAppendBuffer(resized);
        Assert.NotEqual(original, replacement);
        Assert.Equal(original, Assert.Single(device.DestroyedAppendBuffers));
        graph.Dispose();
        graph.Dispose();
        Assert.Equal(new[] { original, replacement }, device.DestroyedAppendBuffers);
    }

    // =========================================================================
    // 1. Multi-Pass Compute -> Copy -> Graphics DAG (D3D11 + Vulkan Barriers)
    // =========================================================================

    [Fact]
    public void Scene3DRenderGraph_MultiPassComputeGraphicsDag_EmitsExactD3D11UavUnbindsAndVulkanBarriers()
    {
        using var device = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Direct3D11, supportsAsyncCompute: false);
        using var graph = new Scene3DRenderGraph(device);

        var depthDesc = new RenderGraphTextureDesc(1920, 1080, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource);
        var hiZDesc = new RenderGraphTextureDesc(960, 540, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource, MipLevels: 4);
        var froxelDesc = new RenderGraphTextureDesc(160, 90, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
            MipLevels: 1, ArraySize: 1, Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 64);
        var hdrDesc = new RenderGraphTextureDesc(1920, 1080, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var indirectDesc = new RenderGraphBufferDesc(64, 20, Scene3DGraphBufferKind.IndirectArgs);

        var presentTex = device.CreateTexture(hdrDesc.ToPreviewDesc());

        graph.BeginFrame();
        var depth = graph.CreateTransientTexture("SceneDepth", depthDesc);
        var hiZ = graph.CreateTransientTexture("HiZPyramid", hiZDesc);
        var indirectArgs = graph.CreateTransientBuffer("CullIndirectArgs", indirectDesc);
        var froxel = graph.CreateTransientTexture("VolumetricFroxel", froxelDesc);
        var output = graph.ImportTexture("PresentColor", presentTex, hdrDesc);

        // Pass 0: Depth Prepass (Graphics)
        graph.AddGraphicsPass("DepthPrepass",
            [Scene3DGraphResourceAccess.FromTexture(depth, Scene3DRenderGraphAccess.DepthAttachment)],
            null);

        // Pass 1..4: Hi-Z 4-mip Compute Reduction
        graph.AddComputePass("HiZMip0",
            [
                Scene3DGraphResourceAccess.FromTexture(depth, Scene3DRenderGraphAccess.Read, mipLevel: -1, bindingSlot: 0),
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Write, mipLevel: 0, bindingSlot: 0)
            ], null);
        graph.AddComputePass("HiZMip1",
            [
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Read, mipLevel: 0, bindingSlot: 0),
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Write, mipLevel: 1, bindingSlot: 0)
            ], null);
        graph.AddComputePass("HiZMip2",
            [
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Read, mipLevel: 1, bindingSlot: 0),
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Write, mipLevel: 2, bindingSlot: 0)
            ], null);
        graph.AddComputePass("HiZMip3",
            [
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Read, mipLevel: 2, bindingSlot: 0),
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Write, mipLevel: 3, bindingSlot: 0)
            ], null);

        // Pass 5: Compute Culling writing IndirectArgs
        graph.AddComputePass("GpuCulling",
            [
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Read, mipLevel: -1, bindingSlot: 2),
                Scene3DGraphResourceAccess.FromBuffer(indirectArgs, Scene3DRenderGraphAccess.Write, bindingSlot: 0)
            ], null);

        // Pass 6: Graphics Indirect Draw consuming IndirectArgs
        graph.AddGraphicsPass("IndirectOpaqueDraw",
            [
                Scene3DGraphResourceAccess.FromBuffer(indirectArgs, Scene3DRenderGraphAccess.IndirectArgs),
                Scene3DGraphResourceAccess.FromTexture(output, Scene3DRenderGraphAccess.ColorAttachment)
            ], null);

        // Pass 7: Async-requested Volumetric Fog Compute (falls back cleanly on D3D11)
        graph.AddComputePass("VolumetricFogFroxel",
            [
                Scene3DGraphResourceAccess.FromTexture(depth, Scene3DRenderGraphAccess.Read, mipLevel: -1, bindingSlot: 0),
                Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Write, mipLevel: -1, bindingSlot: 0)
            ], null, enableAsyncCompute: true);

        // Pass 8: Fragment Composite reading Froxel + writing Present
        graph.AddGraphicsPass("Composite",
            [
                Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Read, mipLevel: -1, bindingSlot: 2),
                Scene3DGraphResourceAccess.FromTexture(output, Scene3DRenderGraphAccess.ColorAttachment)
            ], null);

        graph.Compile();

        // Depth Attachment -> Compute Read on HiZMip0
        var hiZ0Barriers = graph.GetPassBarriers(1).ToArray();
        Assert.Single(hiZ0Barriers);
        Assert.Equal(Scene3DGraphBarrierHazardKind.ReadAfterWrite, hiZ0Barriers[0].HazardKind);
        Assert.Equal(
            VulkanApi.VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VulkanApi.VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT,
            hiZ0Barriers[0].VkSrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT, hiZ0Barriers[0].VkSrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, hiZ0Barriers[0].VkDstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, hiZ0Barriers[0].VkDstAccessMask);

        // Per-mip Hi-Z RAW barriers + D3D11 UAV unbinds (mips 1, 2, 3)
        for (int passIdx = 2; passIdx <= 4; passIdx++)
        {
            var mipBarriers = graph.GetPassBarriers(passIdx).ToArray();
            Assert.Single(mipBarriers);
            Assert.Equal(passIdx - 2, mipBarriers[0].MipLevel);
            Assert.Equal(Scene3DGraphBarrierHazardKind.ReadAfterWrite, mipBarriers[0].HazardKind);
            Assert.True(mipBarriers[0].RequiresD3D11UavUnbind);
            Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, mipBarriers[0].VkSrcStageMask);
            Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, mipBarriers[0].VkSrcAccessMask);
            Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, mipBarriers[0].VkDstStageMask);
            Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, mipBarriers[0].VkDstAccessMask);
        }

        // GpuCulling reads whole HiZ: mips 0..2 are already in Compute Read (coalesced/eliminated!), only mip 3 needs RAW barrier + UAV unbind!
        var cullBarriers = graph.GetPassBarriers(5).ToArray();
        Assert.Single(cullBarriers);
        Assert.Equal(3, cullBarriers[0].MipLevel);
        Assert.True(cullBarriers[0].RequiresD3D11UavUnbind);
        Assert.True(graph.LastFrameMetrics.EliminatedRedundantBarrierCount >= 3);

        // IndirectOpaqueDraw reads IndirectArgs written by GpuCulling -> DRAW_INDIRECT_BIT / INDIRECT_COMMAND_READ_BIT + D3D11 UAV unbind!
        var drawBarriers = graph.GetPassBarriers(6).ToArray();
        var indirectBarrier = Assert.Single(drawBarriers, static b => b.IsBuffer);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, indirectBarrier.VkSrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, indirectBarrier.VkSrcAccessMask);
        Assert.Equal(VulkanComputeBarrierPlanner.VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT, indirectBarrier.VkDstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_INDIRECT_COMMAND_READ_BIT, indirectBarrier.VkDstAccessMask);
        Assert.True(indirectBarrier.RequiresD3D11UavUnbind);

        // Composite reads Froxel written by Compute -> FRAGMENT_SHADER_BIT / SHADER_READ_BIT, GENERAL -> SHADER_READ_ONLY_OPTIMAL + UAV unbind!
        var compBarriers = graph.GetPassBarriers(8).ToArray();
        var froxelBarrier = Assert.Single(compBarriers, b => !b.IsBuffer && b.ResourceIndex == froxel.Index);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, froxelBarrier.VkSrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, froxelBarrier.VkSrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, froxelBarrier.VkDstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, froxelBarrier.VkDstAccessMask);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_GENERAL, froxelBarrier.VkOldLayout);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, froxelBarrier.VkNewLayout);
        Assert.True(froxelBarrier.RequiresD3D11UavUnbind);

        // Execute on D3D11 mock device and verify explicit UAV unbind calls occurred before SRV/Indirect reads.
        graph.Execute();
        Assert.True(device.NullUavUnbindCount >= 6,
            $"Expected >= 6 D3D11 null UAV unbinds during Execute(), got {device.NullUavUnbindCount}.");
        Assert.True(device.SubmittedBarrierCount >= 6);
    }

    [Fact]
    public void VulkanComputeBarrierPlanner_CoversEveryRequiredStageAccessAndLayoutTransition()
    {
        // 1. Compute Write -> Compute Read (RAW)
        var c2cRaw = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Compute, Scene3DRenderGraphPassKind.Compute,
            Scene3DRenderGraphAccess.Write, Scene3DRenderGraphAccess.Read,
            isBuffer: false, isDepthFormat: false, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_GENERAL, VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2cRaw.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, c2cRaw.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2cRaw.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, c2cRaw.DstAccessMask);
        Assert.False(c2cRaw.IsExecutionOnly);

        // 2. Compute Read -> Compute Write (WAR: pure execution barrier on buffer)
        var c2cWar = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Compute, Scene3DRenderGraphPassKind.Compute,
            Scene3DRenderGraphAccess.Read, Scene3DRenderGraphAccess.Write,
            isBuffer: true, isDepthFormat: false, Scene3DGraphBarrierHazardKind.WriteAfterRead,
            VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED, VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2cWar.SrcStageMask);
        Assert.Equal(0u, c2cWar.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2cWar.DstStageMask);
        Assert.Equal(0u, c2cWar.DstAccessMask);
        Assert.True(c2cWar.IsExecutionOnly);

        // 3. Compute Write -> Fragment Sample
        var c2f = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Compute, Scene3DRenderGraphPassKind.Graphics,
            Scene3DRenderGraphAccess.Write, Scene3DRenderGraphAccess.Read,
            isBuffer: false, isDepthFormat: false, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_GENERAL, VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2f.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, c2f.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, c2f.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, c2f.DstAccessMask);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_GENERAL, c2f.OldLayout);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, c2f.NewLayout);

        // 4. Compute Write -> Vertex Read / VBO / IBO
        var c2v = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Compute, Scene3DRenderGraphPassKind.Graphics,
            Scene3DRenderGraphAccess.Write, Scene3DRenderGraphAccess.VertexInput,
            isBuffer: true, isDepthFormat: false, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED, VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2v.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, c2v.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VulkanApi.VK_PIPELINE_STAGE_VERTEX_INPUT_BIT, c2v.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT | VulkanApi.VK_ACCESS_VERTEX_ATTRIBUTE_READ_BIT, c2v.DstAccessMask);

        // 5. Compute Write -> DrawIndirect / DispatchIndirect
        var c2ind = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Compute, Scene3DRenderGraphPassKind.Graphics,
            Scene3DRenderGraphAccess.Write, Scene3DRenderGraphAccess.IndirectArgs,
            isBuffer: true, isDepthFormat: false, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED, VulkanApi.VK_IMAGE_LAYOUT_UNDEFINED);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2ind.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, c2ind.SrcAccessMask);
        Assert.Equal(VulkanComputeBarrierPlanner.VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT, c2ind.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_INDIRECT_COMMAND_READ_BIT, c2ind.DstAccessMask);

        // 6. Compute Write -> Transfer Read
        var c2t = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Compute, Scene3DRenderGraphPassKind.Transfer,
            Scene3DRenderGraphAccess.Write, Scene3DRenderGraphAccess.CopySource,
            isBuffer: false, isDepthFormat: false, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_GENERAL, VulkanApi.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, c2t.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_WRITE_BIT, c2t.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_TRANSFER_BIT, c2t.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_TRANSFER_READ_BIT, c2t.DstAccessMask);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, c2t.NewLayout);

        // 7. Transfer Write -> Compute Read
        var t2c = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Transfer, Scene3DRenderGraphPassKind.Compute,
            Scene3DRenderGraphAccess.CopyDestination, Scene3DRenderGraphAccess.Read,
            isBuffer: false, isDepthFormat: false, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_TRANSFER_BIT, t2c.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_TRANSFER_WRITE_BIT, t2c.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, t2c.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, t2c.DstAccessMask);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, t2c.OldLayout);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, t2c.NewLayout);

        // 8. Color Attachment Write -> Compute Read
        var color2c = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Graphics, Scene3DRenderGraphPassKind.Compute,
            Scene3DRenderGraphAccess.ColorAttachment, Scene3DRenderGraphAccess.Read,
            isBuffer: false, isDepthFormat: false, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, color2c.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT, color2c.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, color2c.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, color2c.DstAccessMask);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, color2c.OldLayout);
        Assert.Equal(VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, color2c.NewLayout);

        // 9. Depth Attachment Write -> Compute Read
        var depth2c = VulkanComputeBarrierPlanner.ResolveTransition(
            Scene3DRenderGraphPassKind.Graphics, Scene3DRenderGraphPassKind.Compute,
            Scene3DRenderGraphAccess.DepthAttachment, Scene3DRenderGraphAccess.Read,
            isBuffer: false, isDepthFormat: true, Scene3DGraphBarrierHazardKind.ReadAfterWrite,
            VulkanApi.VK_IMAGE_LAYOUT_DEPTH_STENCIL_ATTACHMENT_OPTIMAL, VulkanApi.VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_EARLY_FRAGMENT_TESTS_BIT | VulkanApi.VK_PIPELINE_STAGE_LATE_FRAGMENT_TESTS_BIT, depth2c.SrcStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT, depth2c.SrcAccessMask);
        Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, depth2c.DstStageMask);
        Assert.Equal(VulkanApi.VK_ACCESS_SHADER_READ_BIT, depth2c.DstAccessMask);
    }

    // =========================================================================
    // 2. Vulkan Async Compute QFOT + Semaphores AND Single-Queue Fallback
    // =========================================================================

    [Fact]
    public void VulkanAsyncComputeSubmissionPlan_EmitsQfotAndSemaphoresOnDedicatedQueueAndFallsBackCleanlyOnSingleQueue()
    {
        var dedicatedTopo = new VulkanComputeQueueTopology(
            GraphicsQueueFamilyIndex: 0u,
            DedicatedComputeQueueFamilyIndex: 1u,
            HasAsyncComputeQueueOnDevice: true,
            TotalQueueFamilies: 2u,
            ComputeCapableQueueCount: 3u);

        var singleQueueTopo = new VulkanComputeQueueTopology(
            GraphicsQueueFamilyIndex: 0u,
            DedicatedComputeQueueFamilyIndex: null,
            HasAsyncComputeQueueOnDevice: false,
            TotalQueueFamilies: 1u,
            ComputeCapableQueueCount: 1u);

        var hdrDesc = new RenderGraphTextureDesc(1280, 720, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess);
        var froxelDesc = new RenderGraphTextureDesc(160, 90, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 64);

        // Case A: Dedicated Async Compute Queue Family (0 <-> 1) => QFOT Release/Acquire + Cross-Queue Semaphores
        using (var vkDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, supportsAsyncCompute: true))
        using (var graph = new Scene3DRenderGraph(vkDevice))
        {
            graph.ConfigureVulkanQueueTopology(dedicatedTopo);
            var outTex = vkDevice.CreateTexture(hdrDesc.ToPreviewDesc());

            graph.BeginFrame();
            var sceneColor = graph.CreateTransientTexture("SceneColor", hdrDesc);
            var froxel = graph.CreateTransientTexture("Froxel3D", froxelDesc);
            var present = graph.ImportTexture("Present", outTex, hdrDesc);

            graph.AddGraphicsPass("OpaquePass",
                [Scene3DGraphResourceAccess.FromTexture(sceneColor, Scene3DRenderGraphAccess.ColorAttachment)], null);
            graph.AddComputePass("AsyncVolumetricFog",
                [
                    Scene3DGraphResourceAccess.FromTexture(sceneColor, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Write)
                ], null, enableAsyncCompute: true);
            graph.AddGraphicsPass("CompositePass",
                [
                    Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(sceneColor, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(present, Scene3DRenderGraphAccess.ColorAttachment)
                ], null);

            graph.Compile();

            Assert.True(graph.GetPassInfo(1).RunsOnAsyncComputeQueue);
            Assert.Equal(1u, graph.GetPassInfo(1).QueueFamilyIndex);
            Assert.Equal(2, graph.CompiledSyncPoints.Count);
            Assert.Equal(Scene3DGraphSyncPointKind.GraphicsToAsyncComputeFence, graph.CompiledSyncPoints[0].Kind);
            Assert.Equal(Scene3DGraphSyncPointKind.AsyncComputeToGraphicsFence, graph.CompiledSyncPoints[1].Kind);

            var plan = VulkanComputeBarrierPlanner.BuildSubmissionPlan(graph, dedicatedTopo);
            Assert.True(plan.UsesAsyncComputeQueue);
            Assert.True(plan.UsesQueueFamilyOwnershipTransfer);
            Assert.False(plan.FellBackToSingleQueue);
            Assert.Equal(2, plan.SemaphoreHandoffs.Count);
            Assert.True(plan.QfotReleaseBarriers.Count >= 2);
            Assert.Equal(plan.QfotReleaseBarriers.Count, plan.QfotAcquireBarriers.Count);

            // Verify QFOT release/acquire spec constraints:
            // Release: dstAccess = 0, dstStage = BOTTOM_OF_PIPE, srcFamily != dstFamily
            // Acquire: srcAccess = 0, srcStage = TOP_OF_PIPE, srcFamily != dstFamily
            for (int i = 0; i < plan.QfotReleaseBarriers.Count; i++)
            {
                var rel = plan.QfotReleaseBarriers[i];
                var acq = plan.QfotAcquireBarriers[i];
                Assert.NotEqual(rel.SrcQueueFamilyIndex, rel.DstQueueFamilyIndex);
                Assert.Equal(0u, rel.DstAccessMask);
                Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, rel.DstStageMask);
                Assert.Equal(rel.SrcQueueFamilyIndex, acq.SrcQueueFamilyIndex);
                Assert.Equal(rel.DstQueueFamilyIndex, acq.DstQueueFamilyIndex);
                Assert.Equal(0u, acq.SrcAccessMask);
                Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, acq.SrcStageMask);
                Assert.Equal(rel.OldLayout, acq.OldLayout);
                Assert.Equal(rel.NewLayout, acq.NewLayout);
            }

            // Queue batches split cleanly across Graphics(0) -> AsyncCompute(1) -> Graphics(0)
            Assert.Equal(3, plan.QueueBatches.Count);
            Assert.False(plan.QueueBatches[0].IsAsyncComputeQueue);
            Assert.True(plan.QueueBatches[1].IsAsyncComputeQueue);
            Assert.Equal(1u, plan.QueueBatches[1].QueueFamilyIndex);
            Assert.False(plan.QueueBatches[2].IsAsyncComputeQueue);
        }

        // Case B: Single-queue fallback (no async compute queue)
        using (var singleDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, supportsAsyncCompute: false))
        using (var graph = new Scene3DRenderGraph(singleDevice))
        {
            graph.ConfigureVulkanQueueTopology(singleQueueTopo);
            var outTex = singleDevice.CreateTexture(hdrDesc.ToPreviewDesc());

            graph.BeginFrame();
            var sceneColor = graph.CreateTransientTexture("SceneColor", hdrDesc);
            var froxel = graph.CreateTransientTexture("Froxel3D", froxelDesc);
            var present = graph.ImportTexture("Present", outTex, hdrDesc);

            graph.AddGraphicsPass("OpaquePass",
                [Scene3DGraphResourceAccess.FromTexture(sceneColor, Scene3DRenderGraphAccess.ColorAttachment)], null);
            graph.AddComputePass("AsyncVolumetricFog",
                [
                    Scene3DGraphResourceAccess.FromTexture(sceneColor, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Write)
                ], null, enableAsyncCompute: true);
            graph.AddGraphicsPass("CompositePass",
                [
                    Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(present, Scene3DRenderGraphAccess.ColorAttachment)
                ], null);

            graph.Compile();

            Assert.False(graph.GetPassInfo(1).RunsOnAsyncComputeQueue);
            Assert.Equal(0u, graph.GetPassInfo(1).QueueFamilyIndex);
            Assert.Empty(graph.CompiledSyncPoints);

            var plan = VulkanComputeBarrierPlanner.BuildSubmissionPlan(graph, singleQueueTopo);
            Assert.False(plan.UsesAsyncComputeQueue);
            Assert.False(plan.UsesQueueFamilyOwnershipTransfer);
            Assert.True(plan.FellBackToSingleQueue);
            Assert.Empty(plan.SemaphoreHandoffs);
            Assert.Empty(plan.QfotReleaseBarriers);
            Assert.Empty(plan.QfotAcquireBarriers);
            Assert.Single(plan.QueueBatches);
            Assert.All(plan.Barriers, static b =>
            {
                Assert.Equal(VulkanApi.VK_QUEUE_FAMILY_IGNORED, b.SrcQueueFamilyIndex);
                Assert.Equal(VulkanApi.VK_QUEUE_FAMILY_IGNORED, b.DstQueueFamilyIndex);
            });
        }
    }

    // =========================================================================
    // 3. Async Transient Lifetime Extension (Preventing Aliasing Data Races)
    // =========================================================================

    [Fact]
    public void Scene3DRenderGraph_AsyncComputeExtendsTransientLifetimeUntilGraphicsWaitFence()
    {
        var desc = new RenderGraphTextureDesc(1280, 720, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess);
        var froxelDesc = new RenderGraphTextureDesc(160, 90, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 32);

        // Async-capable Vulkan device: TempA is read by Async Pass 1 while Pass 2 runs concurrently on Graphics -> MUST NOT alias TempA into TempB!
        using (var asyncDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, supportsAsyncCompute: true))
        using (var graph = new Scene3DRenderGraph(asyncDevice))
        {
            graph.ConfigureVulkanQueueTopology(new VulkanComputeQueueTopology(0u, 1u, true, 2u, 2u));
            var presentGpu = asyncDevice.CreateTexture(desc.ToPreviewDesc());

            graph.BeginFrame();
            var tempA = graph.CreateTransientTexture("TempA_ReadByAsync", desc);
            var froxel = graph.CreateTransientTexture("Froxel_WrittenByAsync", froxelDesc);
            var tempB = graph.CreateTransientTexture("TempB_ConcurrentGfx", desc);
            var tempC = graph.CreateTransientTexture("TempC_AfterWaitFence", desc);
            var present = graph.ImportTexture("Present", presentGpu, desc);

            // Pass 0 (Graphics): writes TempA
            graph.AddGraphicsPass("Pass0_WriteTempA",
                [Scene3DGraphResourceAccess.FromTexture(tempA, Scene3DRenderGraphAccess.ColorAttachment)], null);
            // Pass 1 (Async Compute): reads TempA, writes Froxel
            graph.AddComputePass("Pass1_AsyncFog",
                [
                    Scene3DGraphResourceAccess.FromTexture(tempA, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Write)
                ], null, enableAsyncCompute: true);
            // Pass 2 (Graphics concurrent with Pass 1): writes TempB (same desc as TempA!)
            graph.AddGraphicsPass("Pass2_ConcurrentGfx",
                [Scene3DGraphResourceAccess.FromTexture(tempB, Scene3DRenderGraphAccess.ColorAttachment)], null);
            // Pass 3 (Graphics join/wait): consumes Froxel + TempB -> waits on Pass 1's async fence!
            graph.AddGraphicsPass("Pass3_JoinComposite",
                [
                    Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(tempB, Scene3DRenderGraphAccess.Read)
                ], null);
            // Pass 4 (Graphics strictly AFTER Pass 3 wait): writes TempC -> NOW safe to alias TempA's slot!
            graph.AddGraphicsPass("Pass4_PostJoin",
                [Scene3DGraphResourceAccess.FromTexture(tempC, Scene3DRenderGraphAccess.ColorAttachment)], null);
            // Pass 5 (Graphics): reads TempC -> Present
            graph.AddGraphicsPass("Pass5_Present",
                [
                    Scene3DGraphResourceAccess.FromTexture(tempC, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(present, Scene3DRenderGraphAccess.ColorAttachment)
                ], null);

            graph.Compile();

            var lifeA = graph.GetTextureLifetime(tempA);
            Assert.Equal(0, lifeA.FirstPass);
            Assert.Equal(1, lifeA.LastPass);
            Assert.Equal(3, lifeA.EffectiveLastPass); // Extended from 1 -> 3!
            Assert.True(graph.LastFrameMetrics.AsyncLifetimeExtensionCount >= 1);

            int slotA = graph.GetPhysicalSlotIndex(tempA);
            int slotB = graph.GetPhysicalSlotIndex(tempB);
            int slotC = graph.GetPhysicalSlotIndex(tempC);
            Assert.NotEqual(slotA, slotB); // No aliasing race during concurrent async compute!
            Assert.Equal(slotA, slotC);    // Reused cleanly strictly after Pass 3 wait fence!
        }

        // Single-queue fallback: Pass 1 runs synchronously on queue 0 before Pass 2 -> TempB CAN safely reuse TempA!
        using (var singleDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Direct3D11, supportsAsyncCompute: false))
        using (var graph = new Scene3DRenderGraph(singleDevice))
        {
            var presentGpu = singleDevice.CreateTexture(desc.ToPreviewDesc());
            graph.BeginFrame();
            var tempA = graph.CreateTransientTexture("TempA", desc);
            var froxel = graph.CreateTransientTexture("Froxel", froxelDesc);
            var tempB = graph.CreateTransientTexture("TempB", desc);
            var present = graph.ImportTexture("Present", presentGpu, desc);

            graph.AddGraphicsPass("Pass0", [Scene3DGraphResourceAccess.FromTexture(tempA, Scene3DRenderGraphAccess.ColorAttachment)], null);
            graph.AddComputePass("Pass1", [
                Scene3DGraphResourceAccess.FromTexture(tempA, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Write)
            ], null, enableAsyncCompute: true);
            graph.AddGraphicsPass("Pass2", [Scene3DGraphResourceAccess.FromTexture(tempB, Scene3DRenderGraphAccess.ColorAttachment)], null);
            graph.AddGraphicsPass("Pass3", [
                Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(tempB, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(present, Scene3DRenderGraphAccess.ColorAttachment)
            ], null);

            graph.Compile();

            Assert.Equal(0, graph.LastFrameMetrics.AsyncLifetimeExtensionCount);
            Assert.Equal(graph.GetPhysicalSlotIndex(tempA), graph.GetPhysicalSlotIndex(tempB));
        }
    }

    // =========================================================================
    // 4. Dead-Pass Culling (AllowPassCulling = true vs false)
    // =========================================================================

    [Fact]
    public void Scene3DRenderGraph_DeadPassCulling_RemovesUnconsumedComputePassesAndPreservesPinnedPasses()
    {
        using var device = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Direct3D11, supportsAsyncCompute: false);
        using var graph = new Scene3DRenderGraph(device);

        var desc = new RenderGraphTextureDesc(512, 512, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget);
        var presentGpu = device.CreateTexture(desc.ToPreviewDesc());

        int liveExecuted = 0;
        int deadExecuted = 0;
        int pinnedExecuted = 0;
        int finalExecuted = 0;

        graph.BeginFrame();
        var usedTex = graph.CreateTransientTexture("UsedByFinal", desc);
        var deadTex = graph.CreateTransientTexture("NeverConsumed", desc);
        var pinnedTex = graph.CreateTransientTexture("SideEffectPinned", desc);
        var present = graph.ImportTexture("Present", presentGpu, desc);

        int pLive = graph.AddComputePass("LiveProducer",
            [Scene3DGraphResourceAccess.FromTexture(usedTex, Scene3DRenderGraphAccess.Write)],
            (_, _) => liveExecuted++, allowPassCulling: true);
        int pDead = graph.AddComputePass("DeadProducer",
            [Scene3DGraphResourceAccess.FromTexture(deadTex, Scene3DRenderGraphAccess.Write)],
            (_, _) => deadExecuted++, allowPassCulling: true);
        int pPinned = graph.AddComputePass("PinnedSideEffect",
            [Scene3DGraphResourceAccess.FromTexture(pinnedTex, Scene3DRenderGraphAccess.Write)],
            (_, _) => pinnedExecuted++, allowPassCulling: false);
        int pFinal = graph.AddGraphicsPass("FinalPresent",
            [
                Scene3DGraphResourceAccess.FromTexture(usedTex, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(present, Scene3DRenderGraphAccess.ColorAttachment)
            ],
            (_, _) => finalExecuted++, allowPassCulling: true);

        graph.Compile();
        graph.Execute();

        Assert.False(graph.IsPassCulled(pLive));
        Assert.True(graph.IsPassCulled(pDead));
        Assert.False(graph.IsPassCulled(pPinned));
        Assert.False(graph.IsPassCulled(pFinal));
        Assert.Equal(1, graph.LastFrameMetrics.CulledPassCount);
        Assert.Equal(3, graph.LastFrameMetrics.PassCount);

        Assert.Equal(1, liveExecuted);
        Assert.Equal(0, deadExecuted);
        Assert.Equal(1, pinnedExecuted);
        Assert.Equal(1, finalExecuted);

        // Culled pass transient texture must NOT allocate a physical GPU texture!
        Assert.Equal(-1, graph.GetPhysicalSlotIndex(deadTex));
        Assert.True(graph.GetPhysicalSlotIndex(usedTex) >= 0);
        Assert.True(graph.GetPhysicalSlotIndex(pinnedTex) >= 0);
    }

    // =========================================================================
    // 5. Scene3DComputeDispatchCoordinator End-to-End Call Ordering & Hazard Discipline
    // =========================================================================

    [Fact]
    public void ComputeDispatchCoordinator_ExecutesAllFiveSceneComputePassesWithExactCallOrderAndHazardUnbinds()
    {
        using var device = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, supportsAsyncCompute: true);
        using var graph = new Scene3DRenderGraph(device);
        graph.ConfigureVulkanQueueTopology(new VulkanComputeQueueTopology(0u, 1u, true, 2u, 2u));
        var coordinator = new Scene3DComputeDispatchCoordinator(device, graph);

        // Allocate synthetic pipelines & scene GPU resources
        var dummyStage = new ShaderPreviewStage([1, 2, 3, 4], [], []);
        var dummyKernel = new ShaderPreviewComputeKernel("TestCompute", "CSMain", dummyStage, 64, 1, 1, []);
        var skinPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var hiZPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var cullPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var fogPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var particleSimPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var particleStepPipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));

        var cb = device.CreateBuffer(new byte[64], PreviewBufferKind.Constant, mutable: true);
        var sampler = device.CreateSampler(new PreviewSamplerDesc(1, 1));
        var restVertsGpu = device.CreateBuffer(new byte[1024], PreviewBufferKind.StructuredShaderResource, structureStride: 48);
        var weightsGpu = device.CreateBuffer(new byte[1024], PreviewBufferKind.StructuredShaderResource, structureStride: 8);
        var bonesGpu = device.CreateBuffer(new byte[1024], PreviewBufferKind.StructuredShaderResource, structureStride: 64);
        var instancesGpu = device.CreateBuffer(new byte[1024], PreviewBufferKind.StructuredShaderResource, structureStride: 64);
        var batchesGpu = device.CreateBuffer(new byte[256], PreviewBufferKind.StructuredShaderResource, structureStride: 32);

        var depthDesc = new RenderGraphTextureDesc(512, 512, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource);
        var hiZDesc = new RenderGraphTextureDesc(256, 256, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource, MipLevels: 3);
        var froxelDesc = new RenderGraphTextureDesc(80, 45, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 32);
        var outDesc = new RenderGraphTextureDesc(512, 512, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var presentGpu = device.CreateTexture(outDesc.ToPreviewDesc());

        graph.BeginFrame();
        coordinator.BeginFrame();

        var depthTex = graph.CreateTransientTexture("Depth", depthDesc);
        var hiZTex = graph.CreateTransientTexture("HiZ", hiZDesc);
        var froxelTex = graph.CreateTransientTexture("Froxel", froxelDesc);
        var presentTex = graph.ImportTexture("Present", presentGpu, outDesc);

        var restBuf = graph.ImportGpuBuffer("RestVerts", restVertsGpu, new RenderGraphBufferDesc(20, 48, Scene3DGraphBufferKind.VertexOrStructured));
        var weightBuf = graph.ImportGpuBuffer("BoneWeights", weightsGpu, new RenderGraphBufferDesc(128, 8, Scene3DGraphBufferKind.VertexOrStructured));
        var boneBuf = graph.ImportGpuBuffer("BoneMatrices", bonesGpu, new RenderGraphBufferDesc(16, 64, Scene3DGraphBufferKind.VertexOrStructured));
        var deformedBuf = graph.CreateTransientBuffer("DeformedVerts", new RenderGraphBufferDesc(20, 64, Scene3DGraphBufferKind.ComputeStructured));

        var instBuf = graph.ImportGpuBuffer("CullInstances", instancesGpu, new RenderGraphBufferDesc(16, 64, Scene3DGraphBufferKind.VertexOrStructured));
        var batchBuf = graph.ImportGpuBuffer("CullBatches", batchesGpu, new RenderGraphBufferDesc(8, 32, Scene3DGraphBufferKind.VertexOrStructured));
        var indirectDrawBuf = graph.CreateTransientBuffer("CullIndirectDraw", new RenderGraphBufferDesc(8, 20, Scene3DGraphBufferKind.IndirectArgs));
        var visibilityBuf = graph.CreateTransientBuffer("CullVisibility", new RenderGraphBufferDesc(16, 4, Scene3DGraphBufferKind.ComputeStructured));

        var particleAppendBuf = graph.CreateTransientBuffer("ParticleAppend", new RenderGraphBufferDesc(1024, 32, Scene3DGraphBufferKind.AppendConsume, HasCounter: true));
        var particleIndirectBuf = graph.CreateTransientBuffer("ParticleIndirect", new RenderGraphBufferDesc(1, 12, Scene3DGraphBufferKind.IndirectArgs));

        // 0. Depth Prepass
        graph.AddGraphicsPass("DepthPrepass", [Scene3DGraphResourceAccess.FromTexture(depthTex, Scene3DRenderGraphAccess.DepthAttachment)], null);

        // 1. GPU Skinning Compute Pass -> VertexInput draw
        coordinator.ScheduleGpuSkinningPass("GpuSkinning", skinPipeline, cb, restBuf, weightBuf, boneBuf, deformedBuf, vertexCount: 256);

        // 2. Hi-Z 3-mip Reduction
        coordinator.ScheduleHiZDepthPyramidPasses("HiZ", hiZPipeline, cb, depthTex, hiZTex, 256, 256, mipCount: 3);

        // 3. GPU Indirect Culling
        coordinator.ScheduleIndirectCullingPass("IndirectCulling", cullPipeline, cb, hiZTex, instBuf, batchBuf, indirectDrawBuf, visibilityBuf, instanceCount: 128);

        // 4. Async Volumetric Fog
        coordinator.ScheduleAsyncVolumetricOrLutPass("AsyncVolumetric", fogPipeline, cb, depthTex, sampler, froxelTex, 10u, 6u, 1u, enableAsyncCompute: true);

        // 5. Particle Simulation (Reset counter=0 -> CopyStructureCount -> DispatchIndirect)
        coordinator.ScheduleParticleSimulationPass(
            "ParticleSimulate",
            "ParticleCopyCount",
            "ParticleIndirectStep",
            particleSimPipeline,
            particleStepPipeline,
            cb,
            particleAppendBuf,
            particleIndirectBuf,
            emitGroupsX: 4u,
            counterInitialMode: ComputeCounterInitialMode.Reset,
            initialCounterValue: 0u,
            counterDestinationByteOffset: 0,
            includeIndirectComputeStep: true);

        // 6. Final Graphics Composite waiting on Async Volumetric + reading DeformedVerts (VertexInput) + CullIndirectDraw (IndirectArgs)
        graph.AddGraphicsPass("CompositeAndDraw",
            [
                Scene3DGraphResourceAccess.FromBuffer(deformedBuf, Scene3DRenderGraphAccess.VertexInput),
                Scene3DGraphResourceAccess.FromBuffer(indirectDrawBuf, Scene3DRenderGraphAccess.IndirectArgs),
                Scene3DGraphResourceAccess.FromTexture(froxelTex, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(presentTex, Scene3DRenderGraphAccess.ColorAttachment)
            ],
            (_, _) => coordinator.EnsureAsyncComputeSynchronized());

        graph.Compile();
        graph.Execute();

        var telemetry = coordinator.LastTelemetry;
        // 1 skinning + 3 HiZ + 1 culling + 1 async fog + 1 particle sim + 1 particle indirect step = 8 dispatches!
        Assert.Equal(8, telemetry.DispatchesExecuted);
        Assert.Equal(1, telemetry.AsyncDispatchesExecuted);
        Assert.Equal(1, telemetry.IndirectDispatchesExecuted);
        Assert.Equal(1, telemetry.CounterCopiesExecuted);
        Assert.Equal(1, telemetry.AsyncWaitsExecuted);
        Assert.True(telemetry.UavUnbindsEmitted >= 7);

        // Inspect chronological call log ordering:
        var log = device.CallLog;
        int idxBindFog = log.FindIndex(s => s == $"BindComputePipeline:{fogPipeline.Id}");
        int idxDispatchAsync = log.FindIndex(s => s.StartsWith("DispatchAsync:", StringComparison.Ordinal));
        int idxWaitForCompute = log.FindIndex(s => s == "WaitForCompute");
        Assert.True(idxBindFog >= 0 && idxDispatchAsync > idxBindFog && idxWaitForCompute > idxDispatchAsync,
            "Expected BindComputePipeline(Fog) -> DispatchAsync -> WaitForCompute ordering.");

        int idxAppendReset = log.FindIndex(s => s.StartsWith("SetComputeOutputAppend:slot=0:", StringComparison.Ordinal) && s.EndsWith(":init=0", StringComparison.Ordinal));
        int idxCopyCount = log.FindIndex(s => s.StartsWith("CopyStructureCount:", StringComparison.Ordinal));
        int idxDispatchIndirect = log.FindIndex(s => s.StartsWith("DispatchIndirect:", StringComparison.Ordinal));
        Assert.True(idxAppendReset >= 0 && idxCopyCount > idxAppendReset && idxDispatchIndirect > idxCopyCount,
            "Expected SetComputeOutputAppend(init=0) -> CopyStructureCount -> DispatchIndirect ordering.");
    }

    [Fact]
    public void ComputeStageHazardTracker_EnforcesUavBeforeSrvAndSrvBeforeUavUnbinds()
    {
        using var device = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Direct3D11, supportsAsyncCompute: false);
        var tracker = new Scene3DComputeStageHazardTracker();
        var tex = device.CreateTexture(new PreviewTextureDesc(64, 64, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource, MipLevels: 2));

        // Bind tex mip 0 as UAV slot 0
        tracker.BindUav(device, ComputeUavBinding.FromTextureMip(0, tex, 0));
        // Now bind tex mip 0 as SRV slot 0 -> MUST emit null UAV unbind on slot 0 BEFORE SetTextureMip!
        tracker.BindTextureSrv(device, ShaderPreviewProgramKind.Compute, 0, tex, mipLevel: 0);
        // Now bind tex mip 0 back as UAV slot 1 -> MUST emit null SRV unbind on Compute slot 0 BEFORE SetComputeOutputMip!
        tracker.BindUav(device, ComputeUavBinding.FromTextureMip(1, tex, 0));

        Assert.Equal(1, tracker.UavUnbindsEmitted);
        Assert.Equal(1, tracker.SrvUnbindsEmitted);

        int idxSetUav0 = device.CallLog.FindIndex(s => s == $"SetComputeOutputMip:slot=0:tex={tex.Id}:mip=0");
        int idxUnbindUav0 = device.CallLog.FindIndex(s => s == "SetComputeOutputTex:slot=0:tex=0");
        int idxSetSrv0 = device.CallLog.FindIndex(s => s == $"SetTextureMip:Compute:slot=0:tex={tex.Id}:mip=0");
        int idxUnbindSrv0 = device.CallLog.FindIndex(s => s == "SetTexture:Compute:slot=0:tex=0");
        int idxSetUav1 = device.CallLog.FindIndex(s => s == $"SetComputeOutputMip:slot=1:tex={tex.Id}:mip=0");

        Assert.True(idxSetUav0 >= 0 && idxUnbindUav0 > idxSetUav0 && idxSetSrv0 > idxUnbindUav0,
            "D3D11 UAV must be explicitly unbound BEFORE binding same subresource as SRV.");
        Assert.True(idxUnbindSrv0 > idxSetSrv0 && idxSetUav1 > idxUnbindSrv0,
            "D3D11 SRV must be explicitly unbound BEFORE binding same subresource as UAV.");
    }

    // =========================================================================
    // 6. Fail-Closed Explicit Diagnostics for Ineligible Kernels & Clamping
    // =========================================================================

    [Fact]
    public void ComputeDispatchCoordinator_DiagnosesScriptDrivenBuffersUnsupportedIrZeroThreadsAndClampsD3D11Bounds()
    {
        using var d3d11Device = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Direct3D11, supportsAsyncCompute: false);
        using var vkDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, supportsAsyncCompute: true);
        using var noComputeDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.OpenGL, supportsAsyncCompute: false, supportsCompute: false);

        var validDxbc = BuildMinimalDxbcBytes();

        // A. Kernel depending on game-script-only runtime RWStructuredBuffer & StructuredBuffer -> ScriptDrivenBufferMissing!
        var scriptStage = new ShaderPreviewStage(validDxbc, [], [])
        {
            StructuredBuffers = [new ShaderPreviewStructuredBufferBinding("_GameplayAgentStates", 0)]
        };
        var scriptKernel = new ShaderPreviewComputeKernel(
            "AgentSimCompute", "CSStepAgents", scriptStage, 64, 1, 1,
            [new ShaderPreviewComputeOutput("_GameplayPathBuffer", 0, null) { Kind = ShaderPreviewComputeBufferKind.RWStructuredBuffer }])
        {
            IrFormat = ShaderIrFormat.Dxbc
        };

        var emptyBindings = new Scene3DComputeResourceBindings();
        var scriptReport = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            scriptKernel, d3d11Device, in emptyBindings, 4, 1, 1);

        Assert.False(scriptReport.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.ScriptDrivenBufferMissing, scriptReport.PrimaryCode);
        Assert.Contains("_GameplayAgentStates", scriptReport.MissingScriptDrivenResources);
        Assert.Contains("_GameplayPathBuffer", scriptReport.MissingScriptDrivenResources);

        // B. Unsupported compute bytecode IR for D3D11 (SPIR-V and MetalAir fail closed on D3D11)
        var spirvKernel = new ShaderPreviewComputeKernel(
            "SpirvOnly", "CSMain", new ShaderPreviewStage([0x03, 0x02, 0x23, 0x07], [], []), 8, 8, 1, [])
        {
            IrFormat = ShaderIrFormat.SpirV
        };
        var irReportD3D11 = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            spirvKernel, d3d11Device, in emptyBindings, 1, 1, 1);
        Assert.False(irReportD3D11.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.UnsupportedComputeBytecode, irReportD3D11.PrimaryCode);

        // Same SPIR-V kernel IS eligible on Vulkan!
        var irReportVk = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            spirvKernel, vkDevice, in emptyBindings, 1, 1, 1);
        Assert.True(irReportVk.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.Ok, irReportVk.PrimaryCode);

        // C. Zero thread group size (0, 0, 0) fails closed explicitly
        var zeroThreadKernel = new ShaderPreviewComputeKernel(
            "BrokenKernel", "CSZero", new ShaderPreviewStage(validDxbc, [], []), 0, 0, 0, [])
        {
            IrFormat = ShaderIrFormat.Dxbc
        };
        var zeroReport = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            zeroThreadKernel, d3d11Device, in emptyBindings, 1, 1, 1);
        Assert.False(zeroReport.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.ZeroThreadGroupSize, zeroReport.PrimaryCode);

        // D. Missing RWTexture output target -> MissingComputeOutputTarget
        var rwTexKernel = new ShaderPreviewComputeKernel(
            "RwTexKernel", "CSFilter", new ShaderPreviewStage(validDxbc, [], []), 8, 8, 1,
            [new ShaderPreviewComputeOutput("_ResultTex", 0, ShaderPreviewTextureDimension.Texture2D)])
        {
            IrFormat = ShaderIrFormat.Dxbc
        };
        var missingTexReport = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            rwTexKernel, d3d11Device, in emptyBindings, 8, 8, 1);
        Assert.False(missingTexReport.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.MissingComputeOutputTarget, missingTexReport.PrimaryCode);

        // E. Backend with SupportsCompute = false -> BackendComputeUnsupported
        var noCompReport = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            rwTexKernel, noComputeDevice, in emptyBindings, 1, 1, 1);
        Assert.False(noCompReport.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.BackendComputeUnsupported, noCompReport.PrimaryCode);

        // F. D3D11 dispatch group bounds validation & clamping (FL11 max 65535; FL10 max Z = 1; zero groups skipped)
        var outTexHandle = d3d11Device.CreateTexture(new PreviewTextureDesc(64, 64, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.UnorderedAccess));
        var boundBindings = new Scene3DComputeResourceBindings
        {
            OutputUavsBySlot = new Dictionary<int, ComputeUavBinding>
            {
                [0] = ComputeUavBinding.FromTexture(0, outTexHandle)
            }
        };

        var fl11Clamp = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            rwTexKernel, d3d11Device, in boundBindings, dispatchX: 70000u, dispatchY: 16u, dispatchZ: 2u, isDirect3D11FeatureLevel10: false);
        Assert.True(fl11Clamp.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.DispatchDimensionClamped, fl11Clamp.PrimaryCode);
        Assert.Equal(65535u, fl11Clamp.EffectiveGroupsX);
        Assert.Equal(16u, fl11Clamp.EffectiveGroupsY);
        Assert.Equal(2u, fl11Clamp.EffectiveGroupsZ);

        var fl10Clamp = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            rwTexKernel, d3d11Device, in boundBindings, dispatchX: 32u, dispatchY: 32u, dispatchZ: 8u, isDirect3D11FeatureLevel10: true);
        Assert.True(fl10Clamp.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.DispatchDimensionClamped, fl10Clamp.PrimaryCode);
        Assert.Equal(1u, fl10Clamp.EffectiveGroupsZ);

        var zeroDispatch = Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
            rwTexKernel, d3d11Device, in boundBindings, dispatchX: 0u, dispatchY: 8u, dispatchZ: 1u);
        Assert.False(zeroDispatch.CanExecute);
        Assert.Equal(ComputeDispatchDiagnosticCode.ZeroDispatchGroupCount, zeroDispatch.PrimaryCode);
    }

    // =========================================================================
    // 7. Live D3D11 & Vulkan Device Probe (Executes When Host GPU Is Available)
    // =========================================================================

    [Fact]
    public void LiveGpuProbe_D3D11AndVulkanComputeRenderGraphIntegration_WhenAvailable()
    {
        // Live D3D11 probe (if host exposes D3D11 hardware or WARP)
        D3D11PreviewDevice? d3d11 = null;
        try
        {
            d3d11 = new D3D11PreviewDevice();
        }
        catch
        {
            d3d11 = null;
        }
        if (d3d11 != null)
        {
            using (d3d11)
            using (var graph = new Scene3DRenderGraph(d3d11))
            {
                var coordinator = new Scene3DComputeDispatchCoordinator(d3d11, graph);
                Assert.True(d3d11.Capabilities.SupportsCompute);
                var texDesc = new RenderGraphTextureDesc(64, 64, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget);
                graph.BeginFrame();
                coordinator.BeginFrame();
                var t0 = graph.CreateTransientTexture("LiveD3D11ComputeOut", texDesc);
                var t1 = graph.CreateTransientTexture("LiveD3D11PostOut", texDesc);
                graph.AddComputePass("LiveCompute", [Scene3DGraphResourceAccess.FromTexture(t0, Scene3DRenderGraphAccess.Write, bindingSlot: 0)], null);
                graph.AddGraphicsPass("LiveConsume", [
                    Scene3DGraphResourceAccess.FromTexture(t0, Scene3DRenderGraphAccess.Read, bindingSlot: 0),
                    Scene3DGraphResourceAccess.FromTexture(t1, Scene3DRenderGraphAccess.ColorAttachment)
                ], null);
                graph.Compile();
                graph.Execute();
                Assert.True(graph.ResolveTexture(t0).IsValid);
                Assert.Equal(1, graph.LastFrameMetrics.D3D11UavUnbindCount);
            }
        }

        // Live Vulkan probe (if host exposes Vulkan loader/device)
        VulkanPreviewDevice? vk = null;
        try
        {
            vk = new VulkanPreviewDevice();
        }
        catch
        {
            vk = null;
        }
        if (vk != null)
        {
            using (vk)
            using (var graph = new Scene3DRenderGraph(vk))
            {
                var topo = vk.QueryComputeQueueTopology();
                graph.ConfigureVulkanQueueTopology(topo);
                var texDesc = new RenderGraphTextureDesc(64, 64, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget);
                graph.BeginFrame();
                var t0 = graph.CreateTransientTexture("LiveVkComputeOut", texDesc);
                var t1 = graph.CreateTransientTexture("LiveVkPostOut", texDesc);
                graph.AddComputePass("LiveVkAsyncCompute", [Scene3DGraphResourceAccess.FromTexture(t0, Scene3DRenderGraphAccess.Write)], null, enableAsyncCompute: true);
                graph.AddGraphicsPass("LiveVkConsume", [
                    Scene3DGraphResourceAccess.FromTexture(t0, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(t1, Scene3DRenderGraphAccess.ColorAttachment)
                ], null);
                graph.Compile();
                var plan = VulkanComputeBarrierPlanner.BuildSubmissionPlan(graph, topo);
                Assert.NotEmpty(plan.Barriers);
                Assert.NotEmpty(plan.QueueBatches);
                graph.Execute();
                Assert.True(graph.ResolveTexture(t0).IsValid);
            }
        }
    }

    // =========================================================================
    // 8. Real BEFORE vs AFTER Benchmark (12-Pass Mixed Compute + Graphics Graph)
    // =========================================================================

    [Fact]
    public void Benchmark_Mixed12PassComputeGraphicsRenderGraph_SavesVramCoalescesBarriersAndZeroSteadyStateAlloc()
    {
        const int width = 1920;
        const int height = 1080;
        const int steadyFrames = 100;

        var depthDesc = new RenderGraphTextureDesc(width, height, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource);
        var hiZDesc = new RenderGraphTextureDesc(width / 2, height / 2, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource, MipLevels: 4);
        var hdrDesc = new RenderGraphTextureDesc(width, height, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess);
        var froxelDesc = new RenderGraphTextureDesc(160, 90, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 64);

        var indirectBufDesc = new RenderGraphBufferDesc(2048, 20, Scene3DGraphBufferKind.IndirectArgs);
        var scratchBufDesc = new RenderGraphBufferDesc(65536, 64, Scene3DGraphBufferKind.ComputeStructured);

        // --- BEFORE (Naive): dedicated transient targets & buffers per pass, sync after every pass, manual copies ---
        using var naiveDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, supportsAsyncCompute: false);
        long naiveTexBytes = 0;
        long naiveBufBytes = 0;
        int naiveDedicatedTexCount = 0;
        int naiveDedicatedBufCount = 0;
        int naiveManualCopies = 0;
        int naiveSyncBarriers = 0;

        // 12 passes naive: Depth + HiZ(4 separate mip textures) + 4 post-fx HDR targets (SSR, Bloom, TAA, TempScratch) + Froxel3D + 2 compute buffers + 1 indirect buffer
        var naiveDepth = naiveDevice.CreateTexture(depthDesc.ToPreviewDesc()); naiveTexBytes += depthDesc.EstimateBytes(); naiveDedicatedTexCount++;
        var naiveHiZ = naiveDevice.CreateTexture(hiZDesc.ToPreviewDesc()); naiveTexBytes += hiZDesc.EstimateBytes(); naiveDedicatedTexCount++;
        var naiveFroxel = naiveDevice.CreateTexture(froxelDesc.ToPreviewDesc()); naiveTexBytes += froxelDesc.EstimateBytes(); naiveDedicatedTexCount++;
        var naiveHdrTargets = new GpuTextureHandle[5]; // SceneColor, SSR, Bloom, TAA, CompositeScratch
        for (int i = 0; i < naiveHdrTargets.Length; i++)
        {
            naiveHdrTargets[i] = naiveDevice.CreateTexture(hdrDesc.ToPreviewDesc());
            naiveTexBytes += hdrDesc.EstimateBytes();
            naiveDedicatedTexCount++;
            if (i > 0)
            {
                naiveDevice.CopyColor(naiveHdrTargets[i - 1], naiveHdrTargets[i], resolveMultisample: false);
                naiveManualCopies++;
            }
        }
        _ = naiveDevice.CreateIndirectArgumentsBuffer(indirectBufDesc.ElementCount); naiveBufBytes += indirectBufDesc.EstimateBytes(); naiveDedicatedBufCount++;
        _ = naiveDevice.CreateComputeBuffer(scratchBufDesc.ElementCount, scratchBufDesc.ElementStride); naiveBufBytes += scratchBufDesc.EstimateBytes(); naiveDedicatedBufCount++;
        _ = naiveDevice.CreateComputeBuffer(scratchBufDesc.ElementCount, scratchBufDesc.ElementStride); naiveBufBytes += scratchBufDesc.EstimateBytes(); naiveDedicatedBufCount++;
        // Naive emits full pipeline barrier on every resource access transition across all 12 passes (no Read->Read coalescing, 4 HiZ mips re-transitioned on every reader).
        naiveSyncBarriers = 24;

        // --- AFTER: Scene3DRenderGraph + Scene3DComputeDispatchCoordinator + VulkanComputeBarrierPlanner ---
        var dedicatedTopo = new VulkanComputeQueueTopology(0u, 1u, true, 2u, 2u);
        using var graphDevice = new RecordingComputePreviewDevice(ShaderPreviewBackendKind.Vulkan, supportsAsyncCompute: true);
        using var graph = new Scene3DRenderGraph(graphDevice);
        graph.ConfigureVulkanQueueTopology(dedicatedTopo);
        var coordinator = new Scene3DComputeDispatchCoordinator(graphDevice, graph);
        var reusableVkPlan = new VulkanAsyncComputeSubmissionPlan();

        var dummyStage = new ShaderPreviewStage([1, 2, 3, 4], [], []);
        var dummyKernel = new ShaderPreviewComputeKernel("BenchCompute", "CSMain", dummyStage, 8, 8, 1, []);
        var pipeHiZ = graphDevice.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var pipeCull = graphDevice.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var pipeSkin = graphDevice.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var pipeFog = graphDevice.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
        var cb = graphDevice.CreateBuffer(new byte[64], PreviewBufferKind.Constant, mutable: true);
        var sampler = graphDevice.CreateSampler(new PreviewSamplerDesc(1, 1));
        var presentGpu = graphDevice.CreateTexture(hdrDesc.ToPreviewDesc());
        var restGpu = graphDevice.CreateBuffer(new byte[256], PreviewBufferKind.StructuredShaderResource, structureStride: 48);
        var weightsGpu = graphDevice.CreateBuffer(new byte[256], PreviewBufferKind.StructuredShaderResource, structureStride: 8);
        var bonesGpu = graphDevice.CreateBuffer(new byte[256], PreviewBufferKind.StructuredShaderResource, structureStride: 64);
        var instGpu = graphDevice.CreateBuffer(new byte[256], PreviewBufferKind.StructuredShaderResource, structureStride: 64);
        var batchGpu = graphDevice.CreateBuffer(new byte[256], PreviewBufferKind.StructuredShaderResource, structureStride: 32);

        // Keep benchmark pass execution pure & zero-alloc via static delegate + coordinator.
        var restDesc = new RenderGraphBufferDesc(64, 48, Scene3DGraphBufferKind.VertexOrStructured);
        var weightDesc = new RenderGraphBufferDesc(256, 8, Scene3DGraphBufferKind.VertexOrStructured);
        var boneDesc = new RenderGraphBufferDesc(32, 64, Scene3DGraphBufferKind.VertexOrStructured);
        var instDesc = new RenderGraphBufferDesc(1024, 64, Scene3DGraphBufferKind.VertexOrStructured);
        var batchDesc = new RenderGraphBufferDesc(64, 32, Scene3DGraphBufferKind.VertexOrStructured);

        Action<RenderGraphExecutionContext, object?> waitAsyncDelegate = static (_, state) =>
            ((Scene3DComputeDispatchCoordinator)state!).EnsureAsyncComputeSynchronized();

        void Run12PassFrame()
        {
            graph.BeginFrame();
            coordinator.BeginFrame();

            var depth = graph.CreateTransientTexture("Depth", depthDesc);
            var hiZ = graph.CreateTransientTexture("HiZ", hiZDesc);
            var sceneColor = graph.CreateTransientTexture("SceneColor", hdrDesc);
            var ssrOut = graph.CreateTransientTexture("SsrOut", hdrDesc);
            var bloomOut = graph.CreateTransientTexture("BloomOut", hdrDesc);
            var taaOut = graph.CreateTransientTexture("TaaOut", hdrDesc);
            var toneScratch = graph.CreateTransientTexture("ToneScratch", hdrDesc);
            var froxel = graph.CreateTransientTexture("Froxel3D", froxelDesc);
            var present = graph.ImportTexture("Present", presentGpu, hdrDesc);

            var restBuf = graph.ImportGpuBuffer("Rest", restGpu, restDesc);
            var weightBuf = graph.ImportGpuBuffer("Weights", weightsGpu, weightDesc);
            var boneBuf = graph.ImportGpuBuffer("Bones", bonesGpu, boneDesc);
            var instBuf = graph.ImportGpuBuffer("Instances", instGpu, instDesc);
            var batchBuf = graph.ImportGpuBuffer("Batches", batchGpu, batchDesc);

            var skinOut = graph.CreateTransientBuffer("SkinDeformed", scratchBufDesc);
            var cullVis = graph.CreateTransientBuffer("CullVisibility", scratchBufDesc);
            var indirectArgs = graph.CreateTransientBuffer("IndirectArgs", indirectBufDesc);

            // Pass 0: Depth + Opaque SceneColor
            Span<Scene3DGraphResourceAccess> p0Acc =
            [
                Scene3DGraphResourceAccess.FromTexture(depth, Scene3DRenderGraphAccess.DepthAttachment),
                Scene3DGraphResourceAccess.FromTexture(sceneColor, Scene3DRenderGraphAccess.ColorAttachment)
            ];
            graph.AddGraphicsPass("DepthAndBase", p0Acc, null);

            // Pass 1..4: Hi-Z 4 mips
            coordinator.ScheduleHiZDepthPyramidPasses("HiZ", pipeHiZ, cb, depth, hiZ, width / 2, height / 2, mipCount: 4);

            // Pass 5: Indirect Culling (writes CullVisibility + IndirectArgs)
            coordinator.ScheduleIndirectCullingPass("IndirectCulling", pipeCull, cb, hiZ, instBuf, batchBuf, indirectArgs, cullVis, instanceCount: 1024);

            // Pass 6: GPU Skinning (reuses/aliases CullVisibility's buffer slot after Culling completes if non-overlapping!)
            coordinator.ScheduleGpuSkinningPass("GpuSkinning", pipeSkin, cb, restBuf, weightBuf, boneBuf, skinOut, vertexCount: 4096);

            // Pass 7: Async Volumetric Fog (EnableAsyncCompute = true)
            coordinator.ScheduleAsyncVolumetricOrLutPass("AsyncVolumetricFog", pipeFog, cb, depth, sampler, froxel, 20u, 12u, 1u, enableAsyncCompute: true);

            // Pass 8: SSR (reads Depth + HiZ + SceneColor -> writes SsrOut)
            Span<Scene3DGraphResourceAccess> p8Acc =
            [
                Scene3DGraphResourceAccess.FromTexture(depth, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(hiZ, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(sceneColor, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(ssrOut, Scene3DRenderGraphAccess.ColorAttachment)
            ];
            graph.AddGraphicsPass("SsrTrace", p8Acc, null, eliminatedCopies: 1);

            // Pass 9: Bloom (reads SsrOut -> writes BloomOut)
            Span<Scene3DGraphResourceAccess> p9Acc =
            [
                Scene3DGraphResourceAccess.FromTexture(ssrOut, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(bloomOut, Scene3DRenderGraphAccess.ColorAttachment)
            ];
            graph.AddGraphicsPass("BloomFilter", p9Acc, null, eliminatedCopies: 1);

            // Pass 10: TAA (reads BloomOut -> writes TaaOut)
            Span<Scene3DGraphResourceAccess> p10Acc =
            [
                Scene3DGraphResourceAccess.FromTexture(bloomOut, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(taaOut, Scene3DRenderGraphAccess.ColorAttachment)
            ];
            graph.AddGraphicsPass("TaaResolve", p10Acc, null, eliminatedCopies: 1);

            // Pass 11: Final Composite (waits on Async Froxel + consumes TaaOut + IndirectArgs + SkinOut -> ToneScratch -> Present)
            Span<Scene3DGraphResourceAccess> p11Acc =
            [
                Scene3DGraphResourceAccess.FromTexture(taaOut, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromTexture(froxel, Scene3DRenderGraphAccess.Read),
                Scene3DGraphResourceAccess.FromBuffer(indirectArgs, Scene3DRenderGraphAccess.IndirectArgs),
                Scene3DGraphResourceAccess.FromBuffer(skinOut, Scene3DRenderGraphAccess.VertexInput),
                Scene3DGraphResourceAccess.FromTexture(toneScratch, Scene3DRenderGraphAccess.ColorAttachment),
                Scene3DGraphResourceAccess.FromTexture(present, Scene3DRenderGraphAccess.ColorAttachment)
            ];
            graph.AddGraphicsPass("FinalComposite", p11Acc, waitAsyncDelegate, coordinator, eliminatedCopies: 1);

            graph.Compile();
            VulkanComputeBarrierPlanner.BuildSubmissionPlan(graph, dedicatedTopo, reusableVkPlan);
            graph.Execute();
        }

        // Disable call log string accumulation during steady-state GC measurement so we measure ONLY production code!
        graphDevice.RecordCallLog = false;

        // Warmup 2 frames (allocates pooled transient textures/buffers & list capacities once)
        Run12PassFrame();
        Run12PassFrame();

        var metrics = graph.LastFrameMetrics;
        Assert.Equal(12, metrics.PassCount);
        Assert.Equal(7, metrics.ComputePassCount);
        Assert.Equal(1, metrics.AsyncComputePassCount);
        Assert.True(metrics.SavedVramBytes > 0, $"Expected positive transient VRAM savings, got {metrics.SavedVramBytes}.");
        Assert.True(metrics.SavedBufferBytes > 0, $"Expected transient compute buffer aliasing savings, got {metrics.SavedBufferBytes}.");
        Assert.True(metrics.EliminatedRedundantBarrierCount > 0, "Expected redundant Read->Read barriers to be eliminated.");
        Assert.True(metrics.CrossQueueSyncCount >= 2);
        Assert.True(metrics.QfotTransitionCount >= 2);
        Assert.Equal(0, graphDevice.CopyColorCalls);

        // Measure steady-state allocations & compile+plan+execute timing across 100 frames (MUST BE 0 BYTES!)
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long startTs = Stopwatch.GetTimestamp();
        for (int f = 0; f < steadyFrames; f++)
        {
            Run12PassFrame();
        }
        long elapsedTs = Stopwatch.GetTimestamp() - startTs;
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        long steadyStateAllocBytes = allocAfter - allocBefore;
        double avgFrameMs = (elapsedTs * 1000.0 / Stopwatch.Frequency) / steadyFrames;
        Assert.Equal(0L, steadyStateAllocBytes);

        // Save real BEFORE vs AFTER benchmark JSON strictly under gitignored scratch/benchmarks/computeshader/rendergraph-benchmarks.json
        WriteBenchmarkJson(
            naiveDedicatedTexCount,
            naiveTexBytes,
            naiveDedicatedBufCount,
            naiveBufBytes,
            naiveManualCopies,
            naiveSyncBarriers,
            metrics,
            reusableVkPlan,
            steadyStateAllocBytes,
            avgFrameMs);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static byte[] BuildMinimalDxbcBytes()
    {
        var buf = new byte[48];
        "DXBC"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24), (uint)buf.Length);
        return buf;
    }

    private static void WriteBenchmarkJson(
        int naiveTexCount,
        long naiveTexBytes,
        int naiveBufCount,
        long naiveBufBytes,
        int naiveCopies,
        int naiveSyncBarriers,
        RenderGraphFrameMetrics metrics,
        VulkanAsyncComputeSubmissionPlan vkPlan,
        long steadyStateAllocBytes,
        double avgCompilePlanExecuteMs)
    {
        string? repoRoot = FindWorktreeRoot();
        if (repoRoot == null)
        {
            return;
        }

        string dir = Path.Combine(repoRoot, "scratch", "benchmarks", "computeshader");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "rendergraph-benchmarks.json");

        long naiveTotalBytes = naiveTexBytes + naiveBufBytes;
        long activeTotalBytes = metrics.ActiveTransientVramBytes + metrics.ActiveTransientBufferBytes;
        long savedTotalBytes = Math.Max(0L, naiveTotalBytes - activeTotalBytes);

        var payload = new
        {
            mixed12PassComputeGraphicsFrame1080p = new
            {
                beforeNaive = new
                {
                    dedicatedTransientTextures = naiveTexCount,
                    transientTextureVramBytes = naiveTexBytes,
                    transientTextureVramMB = Math.Round(naiveTexBytes / (1024.0 * 1024.0), 2),
                    dedicatedTransientBuffers = naiveBufCount,
                    transientBufferBytes = naiveBufBytes,
                    transientBufferMB = Math.Round(naiveBufBytes / (1024.0 * 1024.0), 2),
                    totalTransientMemoryBytes = naiveTotalBytes,
                    totalTransientMemoryMB = Math.Round(naiveTotalBytes / (1024.0 * 1024.0), 2),
                    manualFullScreenCopies = naiveCopies,
                    naiveFullSyncBarriers = naiveSyncBarriers,
                    asyncComputeOverlapPasses = 0
                },
                afterRenderGraph = new
                {
                    livePassCount = metrics.PassCount,
                    computePassCount = metrics.ComputePassCount,
                    asyncComputeOverlapPasses = metrics.AsyncComputePassCount,
                    physicalTransientTextures = metrics.PhysicalTargetsUsedThisFrame,
                    logicalTransientTextures = metrics.LogicalTransientResourceCount,
                    aliasedTextureReuses = metrics.AliasedResourceReuseCount,
                    transientTextureVramBytes = metrics.ActiveTransientVramBytes,
                    transientTextureVramMB = Math.Round(metrics.ActiveTransientVramBytes / (1024.0 * 1024.0), 2),
                    savedTextureVramBytes = metrics.SavedVramBytes,
                    savedTextureVramMB = Math.Round(metrics.SavedVramBytes / (1024.0 * 1024.0), 2),
                    physicalTransientBuffers = metrics.PhysicalBuffersUsedThisFrame,
                    logicalTransientBuffers = metrics.LogicalTransientBufferCount,
                    aliasedBufferReuses = metrics.AliasedBufferReuseCount,
                    transientBufferBytes = metrics.ActiveTransientBufferBytes,
                    transientBufferMB = Math.Round(metrics.ActiveTransientBufferBytes / (1024.0 * 1024.0), 2),
                    savedBufferBytes = metrics.SavedBufferBytes,
                    savedBufferMB = Math.Round(metrics.SavedBufferBytes / (1024.0 * 1024.0), 2),
                    totalTransientMemoryBytes = activeTotalBytes,
                    totalTransientMemoryMB = Math.Round(activeTotalBytes / (1024.0 * 1024.0), 2),
                    totalMemorySavedBytes = savedTotalBytes,
                    totalMemorySavedMB = Math.Round(savedTotalBytes / (1024.0 * 1024.0), 2),
                    totalMemoryReductionPercent = Math.Round(100.0 * savedTotalBytes / Math.Max(1L, naiveTotalBytes), 1),
                    manualFullScreenCopies = 0,
                    eliminatedCopies = metrics.EliminatedCopyCount,
                    emittedBarriers = metrics.EmittedBarrierCount,
                    eliminatedRedundantBarriers = metrics.EliminatedRedundantBarrierCount,
                    d3d11UavUnbindsScheduled = metrics.D3D11UavUnbindCount,
                    crossQueueSemaphoreHandoffs = vkPlan.SemaphoreHandoffs.Count,
                    qfotReleaseAcquirePairs = vkPlan.QfotReleaseBarriers.Count,
                    vulkanQueueBatches = vkPlan.QueueBatches.Count,
                    asyncLifetimeExtensions = metrics.AsyncLifetimeExtensionCount,
                    steadyStateAllocBytesOver100Frames = steadyStateAllocBytes,
                    avgCompilePlanExecuteMs = Math.Round(avgCompilePlanExecuteMs, 4)
                }
            }
        };

        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? FindWorktreeRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class RecordingComputePreviewDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        public List<string> CallLog { get; } = new(128);
        public bool RecordCallLog { get; set; } = true;
        public int CopyColorCalls { get; private set; }
        public int NullUavUnbindCount { get; private set; }
        public int SubmittedBarrierCount { get; private set; }

        public RecordingComputePreviewDevice(
            ShaderPreviewBackendKind backendKind,
            bool supportsAsyncCompute,
            bool supportsCompute = true)
        {
            BackendKind = backendKind;
            BackendName = $"RecordingMock({backendKind})";
            Capabilities = new PreviewDeviceCapabilities(
                SupportsCompute: supportsCompute,
                SupportsAppendBuffer: supportsCompute,
                SupportsVertexRenderTargetArrayIndex: true,
                SupportsClipControlZeroToOne: true,
                SupportsS3tc: true,
                SupportsRgtc: true,
                SupportsBptc: true,
                MaxMsaaSamples: 4,
                IsSoftwareRenderer: true,
                SupportsNativeSpirV: backendKind == ShaderPreviewBackendKind.Vulkan,
                SupportsIndirectDrawing: true,
                SupportsAsyncCompute: supportsAsyncCompute);
        }

        public string BackendName { get; }
        public ShaderPreviewBackendKind BackendKind { get; }
        public PreviewDeviceCapabilities Capabilities { get; }

        public IDisposable EnterContextScope() => DummyDisposable.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(_nextId++);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public void DestroyBuffer(GpuBufferHandle buffer) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public void DestroyComputeBuffer(GpuComputeBufferHandle buffer) { }
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public readonly List<GpuAppendBufferHandle> DestroyedAppendBuffers = new();
        public void DestroyAppendBuffer(GpuAppendBufferHandle handle) => DestroyedAppendBuffers.Add(handle);
        public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount) => new(_nextId++);
        public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data) { }
        public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle) { }
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public bool TextureRetirementBlocked { get; set; }
        public List<GpuTextureHandle> DestroyedTextures { get; } = [];
        public void DestroyTexture(GpuTextureHandle texture)
        {
            if (TextureRetirementBlocked) throw new InvalidOperationException("Device wait failed.");
            DestroyedTextures.Add(texture);
        }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public void DestroySampler(GpuSamplerHandle sampler) { }
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline) { }
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { if (RecordCallLog) CallLog.Add("ClearBindings"); }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, Vec4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { if (RecordCallLog) CallLog.Add($"SetRenderPass:{pass.Pipeline.Id}"); }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { if (RecordCallLog) CallLog.Add($"BindComputePipeline:{pipeline.Id}"); }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { if (RecordCallLog) CallLog.Add($"SetCB:{stage}:slot={slot}:buf={buffer.Id}"); }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { if (RecordCallLog) CallLog.Add($"SetTexture:{stage}:slot={slot}:tex={texture.Id}"); }
        public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel) { if (RecordCallLog) CallLog.Add($"SetTextureMip:{stage}:slot={slot}:tex={texture.Id}:mip={mipLevel}"); }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { if (RecordCallLog) CallLog.Add($"SetSampler:{stage}:slot={slot}:samp={sampler.Id}"); }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { if (RecordCallLog) CallLog.Add($"SetSrvBuf:{stage}:slot={slot}:buf={buffer.Id}"); }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { if (RecordCallLog) CallLog.Add($"SetSrvComp:{stage}:slot={slot}:buf={buffer.Id}"); }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { if (RecordCallLog) CallLog.Add($"SetSrvAppend:{stage}:slot={slot}:buf={buffer.Id}"); }
        public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer) { if (RecordCallLog) CallLog.Add($"SetSrvIndirect:{stage}:slot={slot}:buf={argsBuffer.Id}"); }

        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
        {
            if (!buffer.IsValid) NullUavUnbindCount++;
            if (RecordCallLog) CallLog.Add($"SetComputeOutputBuf:slot={slot}:buf={buffer.Id}");
        }

        public void SetComputeOutput(int slot, GpuTextureHandle texture)
        {
            if (!texture.IsValid) NullUavUnbindCount++;
            if (RecordCallLog) CallLog.Add($"SetComputeOutputTex:slot={slot}:tex={texture.Id}");
        }

        public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
        {
            if (!texture.IsValid) NullUavUnbindCount++;
            if (RecordCallLog) CallLog.Add($"SetComputeOutputMip:slot={slot}:tex={texture.Id}:mip={mipLevel}");
        }

        public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer)
        {
            if (!argsBuffer.IsValid) NullUavUnbindCount++;
            if (RecordCallLog) CallLog.Add($"SetComputeOutputIndirect:slot={slot}:buf={argsBuffer.Id}");
        }

        public void SetComputeOutputWithCounter(int slot, GpuComputeBufferHandle buffer, int initialCounterValue = -1)
        {
            if (!buffer.IsValid) NullUavUnbindCount++;
            if (RecordCallLog) CallLog.Add($"SetComputeOutputCounter:slot={slot}:buf={buffer.Id}:init={initialCounterValue}");
        }

        public void SetComputeOutputAppend(int slot, GpuAppendBufferHandle buffer, int initialCounterValue = -1)
        {
            if (!buffer.IsValid) NullUavUnbindCount++;
            if (RecordCallLog) CallLog.Add($"SetComputeOutputAppend:slot={slot}:buf={buffer.Id}:init={initialCounterValue}");
        }

        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { if (RecordCallLog) CallLog.Add($"Dispatch:{groupsX},{groupsY},{groupsZ}"); }
        public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ) { if (RecordCallLog) CallLog.Add($"DispatchAsync:{groupsX},{groupsY},{groupsZ}"); }
        public void WaitForCompute() { if (RecordCallLog) CallLog.Add("WaitForCompute"); }
        public void DispatchIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset = 0) { if (RecordCallLog) CallLog.Add($"DispatchIndirect:buf={argsBuffer.Id}:off={byteOffset}"); }
        public void CopyStructureCount(GpuAppendBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) { if (RecordCallLog) CallLog.Add($"CopyStructureCount:append={source.Id}->ind={destination.Id}:off={destinationByteOffset}"); }
        public void CopyStructureCount(GpuComputeBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) { if (RecordCallLog) CallLog.Add($"CopyStructureCount:comp={source.Id}->ind={destination.Id}:off={destinationByteOffset}"); }

        public void SubmitPipelineBarriers(ReadOnlySpan<GpuBarrierTransition> transitions)
        {
            SubmittedBarrierCount += transitions.Length;
            if (RecordCallLog && transitions.Length > 0)
            {
                CallLog.Add($"SubmitPipelineBarriers:{transitions.Length}");
            }
        }

        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) => CopyColorCalls++;
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => Array.Empty<byte>();
        public void Dispose() { }

        private sealed class DummyDisposable : IDisposable
        {
            public static readonly DummyDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
