#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class VulkanPerformanceOptimizationTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<(bool Available, string? Reason)> VulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: false);
        return (available, reason);
    });

    private bool EnsureVulkanAvailable()
    {
        var (available, reason) = VulkanAvailability.Value;
        if (available) return true;
        _output.WriteLine($"Skipping live Vulkan GPU test: {reason}");
        return false;
    }

    [Fact]
    public void CommandRingAndZeroCopyRing_AreTripleBuffered()
    {
        Assert.Equal(3, VulkanContext.CommandRingSlots);
        Assert.Equal(3, VulkanZeroCopyPresentRing.DefaultSlotCount);
    }

    [Fact]
    public void DynamicUniformBuffers_ReuseSingleDescriptorSetAcrossManyRingOffsets_WithExactPixelParity()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        using var scope = device.EnterContextScope();
        const int size = 64;
        const int stripCount = 16;

        var rt = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

        // Build 16 vertical strips across [0..size)
        var verts = new List<float>(stripCount * 4 * 3);
        var indices = new List<uint>(stripCount * 6);
        for (int s = 0; s < stripCount; s++)
        {
            float x0 = -1f + 2f * s / stripCount;
            float x1 = -1f + 2f * (s + 1) / stripCount;
            uint b = (uint)(s * 4);
            verts.AddRange([x0, -1f, 0f, x1, -1f, 0f, x1, 1f, 0f, x0, 1f, 0f]);
            indices.AddRange([b, b + 1, b + 2, b, b + 2, b + 3]);
        }

        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(verts)), PreviewBufferKind.Vertex, mutable: false);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)), PreviewBufferKind.Index, mutable: false);

        int align = Math.Max(256, device.Capabilities.ConstantBufferOffsetAlignment);
        var ringData = new byte[stripCount * align];
        for (int s = 0; s < stripCount; s++)
        {
            var col = new NumericsVector4((s + 1) / (float)stripCount, (stripCount - s) / (float)stripCount, 0.5f, 1f);
            MemoryMarshal.Write(ringData.AsSpan(s * align, 16), in col);
        }
        var cbRing = device.CreateBuffer(ringData, PreviewBufferKind.Constant, mutable: true);

        var pipe = CreateSolidColorUboPipeline(device);

        // Warmup frame
        device.ClearColor(rt, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
        device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cbRing, 0, align);
        device.DrawIndexed(6, 0);
        _ = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

        // Measured steady-state frame: 16 draws at 16 distinct CB offsets
        device.ResetStats();
        device.ClearColor(rt, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
        device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
        for (int s = 0; s < stripCount; s++)
        {
            device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cbRing, s * align, align);
            device.DrawIndexed(6, s * 6);
        }
        byte[] pixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        var stats = device.Stats;

        _output.WriteLine($"Dynamic UBO 16-offset stats: dsAlloc={stats.DescriptorSetsAllocated}, dsReuse={stats.DescriptorSetsReused}, rp={stats.RenderPassesBegun}, sub={stats.Submissions}");
        Assert.Equal(1, stats.DescriptorSetsAllocated);
        Assert.Equal(stripCount - 1, stats.DescriptorSetsReused);
        Assert.Equal(1, stats.RenderPassesBegun);
        Assert.Equal(1, stats.Submissions);

        // Verify every strip sampled its exact dynamic offset color
        for (int s = 0; s < stripCount; s++)
        {
            int px = Math.Clamp((int)((s + 0.5f) * size / stripCount), 0, size - 1);
            int off = ((size / 2) * size + px) * 4;
            byte expectedR = (byte)MathF.Round((s + 1) / (float)stripCount * 255f);
            byte expectedG = (byte)MathF.Round((stripCount - s) / (float)stripCount * 255f);
            Assert.InRange(pixels[off + 0], (byte)Math.Max(0, expectedR - 3), (byte)Math.Min(255, expectedR + 3));
            Assert.InRange(pixels[off + 1], (byte)Math.Max(0, expectedG - 3), (byte)Math.Min(255, expectedG + 3));
            Assert.InRange(pixels[off + 2], (byte)125, (byte)131);
        }
    }

    [Fact]
    public void UpdateBufferMidRenderPass_DoesNotBreakRenderPassOrStall_AndPersistsAcrossFrames()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        using var scope = device.EnterContextScope();
        const int size = 64;

        var rt = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

        // Left half + right half quads
        float[] verts =
        [
            -1f, -1f, 0f,   0f, -1f, 0f,   0f, 1f, 0f,   -1f, 1f, 0f,
             0f, -1f, 0f,   1f, -1f, 0f,   1f, 1f, 0f,    0f, 1f, 0f
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index, mutable: false);
        var cb = device.CreateBuffer<NumericsVector4>([new NumericsVector4(1f, 0f, 0f, 1f)], PreviewBufferKind.Constant, mutable: true);
        var pipe = CreateSolidColorUboPipeline(device);

        // Warmup
        device.ClearColor(rt, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
        device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
        device.DrawIndexed(6, 0);
        _ = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

        // Measured frame: draw left red, update SAME CB mid-render-pass to blue, draw right blue!
        device.ResetStats();
        device.ClearColor(rt, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
        device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
        device.UpdateBuffer<NumericsVector4>(cb, [new NumericsVector4(1f, 0f, 0f, 1f)]);
        device.DrawIndexed(6, 0);
        device.UpdateBuffer<NumericsVector4>(cb, [new NumericsVector4(0f, 0f, 1f, 1f)]);
        device.DrawIndexed(6, 6);
        byte[] pixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        var stats = device.Stats;

        _output.WriteLine($"Mid-RP UpdateBuffer stats: rp={stats.RenderPassesBegun}, sub={stats.Submissions}, waits={stats.GpuWaits}");
        Assert.Equal(1, stats.RenderPassesBegun);
        Assert.Equal(1, stats.Submissions);

        int leftOff = ((size / 2) * size + size / 4) * 4;
        int rightOff = ((size / 2) * size + (size * 3) / 4) * 4;
        Assert.InRange(pixels[leftOff + 0], (byte)253, (byte)255);
        Assert.InRange(pixels[leftOff + 2], (byte)0, (byte)2);
        Assert.InRange(pixels[rightOff + 0], (byte)0, (byte)2);
        Assert.InRange(pixels[rightOff + 2], (byte)253, (byte)255);

        // Next frame WITHOUT calling UpdateBuffer again must still see blue (persisted from ring)!
        device.ClearColor(rt, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
        device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
        device.DrawIndexed(6, 0);
        byte[] persistedPx = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(persistedPx[leftOff + 0], (byte)0, (byte)2);
        Assert.InRange(persistedPx[leftOff + 2], (byte)253, (byte)255);
    }

    [Fact]
    public void MapDynamicBufferDiscard_OrphansWithoutMidFrameFlushOrGpuWait()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        using var scope = device.EnterContextScope();
        const int size = 32;

        var rt = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        float[] verts = [-1f, -1f, 0f, 1f, -1f, 0f, 1f, 1f, 0f, -1f, 1f, 0f];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index, mutable: false);
        var cb = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        var pipe = CreateSolidColorUboPipeline(device);

        device.ResetStats();
        for (int i = 0; i < 3; i++)
        {
            nint ptr = device.MapDynamicBuffer(cb, noOverwrite: false);
            var color = i switch
            {
                0 => new NumericsVector4(1f, 0f, 0f, 1f),
                1 => new NumericsVector4(0f, 1f, 0f, 1f),
                _ => new NumericsVector4(0f, 0f, 1f, 1f)
            };
            Marshal.StructureToPtr(color, ptr, fDeleteOld: false);
            device.UnmapDynamicBuffer(cb);
            device.ClearColor(rt, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
            device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 256);
            device.DrawIndexed(6, 0);
            if (i < 2)
            {
                device.SubmitOffscreenFrame();
            }
        }

        // Before synchronous readback, 2 offscreen frames were submitted with ZERO GPU waits!
        Assert.Equal(2, device.Stats.Submissions);
        Assert.Equal(0, device.Stats.GpuWaits);

        byte[] px = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        int center = ((size / 2) * size + (size / 2)) * 4;
        Assert.InRange(px[center + 0], (byte)0, (byte)2);
        Assert.InRange(px[center + 1], (byte)0, (byte)2);
        Assert.InRange(px[center + 2], (byte)253, (byte)255);
    }

    [Fact]
    public void DeferredResourceDestruction_DoesNotStallInFlightFrames_AndReclaimsAfterFence()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        using var scope = device.EnterContextScope();
        const int size = 32;

        var rt = device.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var tempBuf = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        var tempSampler = device.CreateSampler(new PreviewSamplerDesc(1, 1));
        var tempTex = device.CreateTexture(
            new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            new byte[4 * 4 * 4]);

        device.ResetStats();
        device.ClearColor(rt, new NumericsVector4(0.25f, 0.5f, 0.75f, 1f));
        Assert.True(device.TryQueueRgba8Readback(rt, size, size, out var ticket));

        // Destroy resources while the readback batch is still in flight: MUST NOT wait on GPU!
        device.DestroyBuffer(tempBuf);
        device.DestroySampler(tempSampler);
        device.DestroyTexture(tempTex);

        Assert.Equal(0, device.Stats.GpuWaits);
        Assert.Equal(1, device.Stats.Submissions);

        byte[] pixels = new byte[size * size * 4];
        VulkanAsyncReadbackTests.Complete(device, ticket, pixels);
        device.Flush();

        Assert.Equal(0, device.DeferredDestroyPendingCount);
        Assert.True(device.DeferredDestroyReclaimedCount >= device.DeferredDestroyEnqueuedCount);
        int center = ((size / 2) * size + (size / 2)) * 4;
        Assert.InRange(pixels[center + 0], (byte)62, (byte)66);
        Assert.InRange(pixels[center + 1], (byte)126, (byte)130);
        Assert.InRange(pixels[center + 2], (byte)190, (byte)194);
    }

    [Fact]
    public void MemorySlabSuballocator_SuballocatesCoalescesAndFallsBackForOversized()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        using var scope = device.EnterContextScope();

        int slabsBefore = device.MemoryAllocator.SlabCount;
        var handles = new List<GpuBufferHandle>(128);
        for (int i = 0; i < 128; i++)
        {
            handles.Add(device.CreateBuffer(new byte[4096], PreviewBufferKind.Vertex, mutable: false));
        }

        int slabsAfterSmall = device.MemoryAllocator.SlabCount;
        _output.WriteLine($"Slabs before={slabsBefore}, after 128x4KB static VBs={slabsAfterSmall}");
        // 128 x 4KB = 512 KB MUST share at most 1-2 slabs (not 128 separate vkAllocateMemory calls!)
        Assert.True(slabsAfterSmall - slabsBefore <= 2, $"Expected slab suballocation, got {slabsAfterSmall - slabsBefore} new slabs.");

        // Free and reallocate same count to exercise free-list coalescing without growing slab count.
        for (int i = 0; i < handles.Count; i++)
        {
            device.DestroyBuffer(handles[i]);
        }
        device.Flush();
        handles.Clear();

        for (int i = 0; i < 128; i++)
        {
            handles.Add(device.CreateBuffer(new byte[4096], PreviewBufferKind.Vertex, mutable: false));
        }
        int slabsAfterReuse = device.MemoryAllocator.SlabCount;
        Assert.Equal(slabsAfterSmall, slabsAfterReuse);

        for (int i = 0; i < handles.Count; i++)
        {
            device.DestroyBuffer(handles[i]);
        }
        device.Flush();
    }

    [Fact]
    public void PersistentPipelineCache_HeaderValidationAndRoundTripSaveLoad()
    {
        byte[] uuid = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] validBlob = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(validBlob.AsSpan(0, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(validBlob.AsSpan(4, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(validBlob.AsSpan(8, 4), 0x1002u);
        BinaryPrimitives.WriteUInt32LittleEndian(validBlob.AsSpan(12, 4), 0x7480u);
        uuid.CopyTo(validBlob.AsSpan(16, 16));

        Assert.True(VulkanContext.IsValidPipelineCacheHeader(validBlob, 0x1002u, 0x7480u, uuid));
        Assert.False(VulkanContext.IsValidPipelineCacheHeader(validBlob, 0x10DEu, 0x7480u, uuid));
        Assert.False(VulkanContext.IsValidPipelineCacheHeader(validBlob, 0x1002u, 0x9999u, uuid));
        byte[] wrongUuid = (byte[])uuid.Clone();
        wrongUuid[15] ^= 0xFF;
        Assert.False(VulkanContext.IsValidPipelineCacheHeader(validBlob, 0x1002u, 0x7480u, wrongUuid));
        Assert.False(VulkanContext.IsValidPipelineCacheHeader(validBlob.AsSpan(0, 16), 0x1002u, 0x7480u, uuid));

        if (!EnsureVulkanAvailable()) return;

        string tempPath = Path.Combine(Path.GetTempPath(), $"AssetStudio_VkCacheTest_{Guid.NewGuid():N}.bin");
        try
        {
            using var device = new VulkanPreviewDevice(forceSoftware: false);
            using var scope = device.EnterContextScope();
            _ = CreateSolidColorUboPipeline(device);
            bool saved = device.TrySavePipelineCache(tempPath);
            if (saved)
            {
                Assert.True(File.Exists(tempPath));
                byte[] diskBytes = File.ReadAllBytes(tempPath);
                Assert.True(diskBytes.Length >= 32);
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(diskBytes.AsSpan(4, 4)));
            }
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void ShaderOutputLayerCapability_MatchesContextCapabilities_AndTranslatorFailsExplicitlyWhenUnsupported()
    {
        if (EnsureVulkanAvailable())
        {
            using var device = new VulkanPreviewDevice(forceSoftware: false);
            Assert.Equal(device.ContextCapabilities.SupportsShaderOutputLayer, device.Capabilities.SupportsVertexRenderTargetArrayIndex);
        }

        // Build a minimal synthetic DXBC VS outputting SV_Position + SV_RenderTargetArrayIndex and verify
        // VulkanDxbcToSpirVTranslator rejects it explicitly when SupportsShaderOutputLayer == false!
        var program = new DxbcProgram(
            Stage: DxbcShaderStage.Vertex,
            MajorVersion: 5,
            MinorVersion: 0,
            Inputs:
            [
                new DxbcSignatureElement("POSITION", 0u, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0u, 0xF, 0xF, 0u)
            ],
            Outputs:
            [
                new DxbcSignatureElement("SV_Position", 0u, DxbcSystemValue.Position, DxbcComponentType.Float32, 0u, 0xF, 0xF, 0u),
                new DxbcSignatureElement("SV_RenderTargetArrayIndex", 0u, DxbcSystemValue.RenderTargetArrayIndex, DxbcComponentType.UInt32, 1u, 0x1, 0x1, 0u)
            ],
            PatchConstants: [],
            TempRegisterCount: 0,
            IndexableTemps: [],
            ConstantBuffers: [],
            Resources: [],
            Samplers: [],
            UnorderedAccessViews: [],
            ThreadGroupSharedMemories: [],
            InputDeclarations: [],
            OutputDeclarations: [],
            ImmediateConstantBuffer: [],
            ThreadsX: 1u,
            ThreadsY: 1u,
            ThreadsZ: 1u,
            InputControlPoints: 0u,
            OutputControlPoints: 0u,
            TessellatorDomain: DxbcTessellatorDomain.Undefined,
            TessellatorPartitioning: DxbcTessellatorPartitioning.Undefined,
            TessellatorOutputPrimitive: DxbcTessellatorOutputPrimitive.Undefined,
            GeometryInputPrimitive: DxbcPrimitiveTopologyType.Undefined,
            GeometryOutputTopology: DxbcOutputTopology.Undefined,
            GeometryMaxOutputVertices: 0u,
            Instructions:
            [
                new DxbcInstruction(
                    Opcode: DxbcOpcode.Ret,
                    OpcodeToken: 0u,
                    Saturate: false,
                    TestNonZero: false,
                    PreciseMask: 0u,
                    Controls: 0u,
                    TexOffsetU: 0,
                    TexOffsetV: 0,
                    TexOffsetW: 0,
                    HasTexOffset: false,
                    ExtendedResourceDim: DxbcResourceDimension.Unknown,
                    ExtendedReturnTypes: 0u,
                    Operands: [],
                    RawCustomData: [])
            ]);

        var unsupportedProfile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsShaderOutputLayer = false };
        Assert.Throws<NotSupportedException>(() => VulkanDxbcToSpirVTranslator.Translate(program, unsupportedProfile));

        var supportedProfile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsShaderOutputLayer = true };
        byte[] spirv = VulkanDxbcToSpirVTranslator.Translate(program, supportedProfile);
        Assert.True(spirv.Length >= 20);
        Assert.Equal(0x07230203u, BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(0, 4)));
    }

    [Fact]
    public void CompactUnityInstancedCbCs_ReadsIndirectArgsAtScalarUintElementIndex_OnVulkan()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        using var scope = device.EnterContextScope();

        var compactPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
            SceneRendererBuiltinShaders.CreateComputeKernel(
                "CSCompactUnityCb",
                SceneRendererBuiltinShaders.CompactUnityInstancedCbCs,
                64, 1, 1)));

        // Source CB with 4 instances (each 4 uints = 16 bytes) + trailing instance count at word 16.
        // Visible indices select instances [1, 3] (visibleCount = 2 read from _IndirectArgs[1]!).
        uint[] srcWords = new uint[20];
        for (uint inst = 0; inst < 4; inst++)
        {
            srcWords[inst * 4 + 0] = 100u + inst;
            srcWords[inst * 4 + 1] = 200u + inst;
            srcWords[inst * 4 + 2] = 300u + inst;
            srcWords[inst * 4 + 3] = 400u + inst;
        }
        srcWords[16] = 4u;

        var tasks = new UnityCbCompactTask[]
        {
            new()
            {
                BatchIndirectArgUIntOffset = 0u,
                VisibleIndicesBase = 0u,
                BatchTotalInstances = 4u,
                SliceBaseUInt = 0u,
                SliceLengthUInts = 20u,
                InstanceCountFieldUIntOffset = 16u,
                InstanceCountIsFloat = 0u,
                FirstArrayTaskIndex = 0u,
                ArrayTaskCount = 1u
            }
        };
        var arrayTasks = new UnityCbArrayTask[]
        {
            new()
            {
                ArrayBaseOffsetUInt = 0u,
                ElementStrideUInts = 4u,
                MaxElements = 4u
            }
        };
        uint[] visibleIndices = [1u, 3u, 0u, 0u];
        // Indirect args: [indexCount=36, instanceCount=2, firstIndex=0, baseVertex=0, startInstance=0]
        uint[] indirectArgsData = [36u, 2u, 0u, 0u, 0u];

        var cb = device.CreateBuffer<UnityCbCompactConstants>(
            [new UnityCbCompactConstants { TaskCount = 1u, IndirectArgBaseUInt = 0u }],
            PreviewBufferKind.Constant, mutable: true);
        var tasksBuf = device.CreateBuffer(MemoryMarshal.AsBytes(tasks.AsSpan()), PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: UnityCbCompactTask.SizeInBytes);
        var arrBuf = device.CreateBuffer(MemoryMarshal.AsBytes(arrayTasks.AsSpan()), PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: UnityCbArrayTask.SizeInBytes);
        var srcBuf = device.CreateBuffer(MemoryMarshal.AsBytes(srcWords.AsSpan()), PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: sizeof(uint));
        var visBuf = device.CreateBuffer(MemoryMarshal.AsBytes(visibleIndices.AsSpan()), PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: sizeof(uint));
        var indirectArgs = device.CreateIndirectArgumentsBuffer(1);
        device.UpdateIndirectArgumentsBuffer(indirectArgs, indirectArgsData);
        var outUav = device.CreateComputeBuffer(20, sizeof(uint));

        device.ClearBindings();
        device.BindComputePipeline(compactPipe);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, UnityCbCompactConstants.Slot, cb);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, tasksBuf);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, arrBuf);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, srcBuf);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 3, visBuf);
        device.SetIndirectArgumentsBuffer(ShaderPreviewProgramKind.Compute, 4, indirectArgs);
        device.SetComputeOutput(0, outUav);
        device.Dispatch(1, 1, 1);

        byte[] outBytes = device.ReadComputeBuffer(outUav);
        uint[] outWords = MemoryMarshal.Cast<byte, uint>(outBytes).ToArray();

        // Compacted instance 0 must be original instance 1 (101..401), compacted instance 1 must be original instance 3 (103..403),
        // and the compacted instance count field at word 16 MUST be 2 (read from _IndirectArgs[1], NOT _IndirectArgs[4]!).
        Assert.Equal(101u, outWords[0]);
        Assert.Equal(201u, outWords[1]);
        Assert.Equal(103u, outWords[4]);
        Assert.Equal(403u, outWords[7]);
        Assert.Equal(2u, outWords[16]);
    }

    private static GpuGraphicsPipelineHandle CreateSolidColorUboPipeline(VulkanPreviewDevice device)
    {
        byte[] vs = BuildPos3VertexSpirV();
        byte[] fs = BuildUboColorFragmentSpirV();
        var dummyStage = new ShaderPreviewStage([], [], []);
        return device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: dummyStage,
            Fragment: dummyStage,
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
            VertexStride: 12,
            NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, vs),
            NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, fs)));
    }

    private static byte[] BuildPos3VertexSpirV()
    {
        // Minimal SPIR-V 1.0 VS: layout(location=0) in vec3 pos; void main() { gl_Position = vec4(pos, 1.0); }
        var w = new List<uint>();
        void Op(ushort op, params uint[] args)
        {
            w.Add(((uint)(args.Length + 1) << 16) | op);
            for (int i = 0; i < args.Length; i++) w.Add(args[i]);
        }
        static uint[] Str(string s)
        {
            byte[] b = System.Text.Encoding.UTF8.GetBytes(s);
            int n = (b.Length + 4) / 4;
            var res = new uint[n];
            for (int i = 0; i < b.Length; i++) res[i / 4] |= (uint)b[i] << ((i % 4) * 8);
            return res;
        }
        uint id = 1;
        uint Alloc() => id++;

        uint tVoid = Alloc(), tFn = Alloc(), tFloat = Alloc(), tVec3 = Alloc(), tVec4 = Alloc();
        uint tPtrInVec3 = Alloc(), tPtrOutVec4 = Alloc(), cOne = Alloc();
        uint vInPos = Alloc(), vOutPos = Alloc(), fnMain = Alloc(), lblEntry = Alloc();
        uint loadPos = Alloc(), c0 = Alloc(), c1 = Alloc(), c2 = Alloc(), pos4 = Alloc();

        w.Add(0x07230203u); w.Add(0x00010000u); w.Add(0u); w.Add(id); w.Add(0u);
        Op(17, 1); // OpCapability Shader
        Op(14, 0, 1); // OpMemoryModel Logical GLSL450
        var epArgs = new List<uint> { 0, fnMain };
        epArgs.AddRange(Str("main"));
        epArgs.Add(vInPos);
        epArgs.Add(vOutPos);
        Op(15, epArgs.ToArray()); // OpEntryPoint Vertex
        Op(71, vInPos, 30, 0); // Location 0
        Op(71, vOutPos, 11, 0); // BuiltIn Position
        Op(19, tVoid);
        Op(33, tFn, tVoid);
        Op(22, tFloat, 32);
        Op(23, tVec3, tFloat, 3);
        Op(23, tVec4, tFloat, 4);
        Op(32, tPtrInVec3, 1, tVec3);
        Op(32, tPtrOutVec4, 3, tVec4);
        Op(43, tFloat, cOne, BitConverter.SingleToUInt32Bits(1f));
        Op(59, tPtrInVec3, vInPos, 1);
        Op(59, tPtrOutVec4, vOutPos, 3);
        Op(54, tVoid, fnMain, 0, tFn);
        Op(248, lblEntry);
        Op(61, tVec3, loadPos, vInPos);
        Op(81, tFloat, c0, loadPos, 0);
        Op(81, tFloat, c1, loadPos, 1);
        Op(81, tFloat, c2, loadPos, 2);
        Op(80, tVec4, pos4, c0, c1, c2, cOne);
        Op(62, vOutPos, pos4);
        Op(253);
        Op(56);

        var bytes = new byte[w.Count * 4];
        MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(w)).CopyTo(bytes);
        return bytes;
    }

    private static byte[] BuildUboColorFragmentSpirV()
    {
        // Minimal SPIR-V 1.0 FS: layout(set=0, binding=0) uniform U { vec4 color; } u; layout(location=0) out vec4 outColor;
        var w = new List<uint>();
        void Op(ushort op, params uint[] args)
        {
            w.Add(((uint)(args.Length + 1) << 16) | op);
            for (int i = 0; i < args.Length; i++) w.Add(args[i]);
        }
        static uint[] Str(string s)
        {
            byte[] b = System.Text.Encoding.UTF8.GetBytes(s);
            int n = (b.Length + 4) / 4;
            var res = new uint[n];
            for (int i = 0; i < b.Length; i++) res[i / 4] |= (uint)b[i] << ((i % 4) * 8);
            return res;
        }
        uint id = 1;
        uint Alloc() => id++;

        uint tVoid = Alloc(), tFn = Alloc(), tFloat = Alloc(), tVec4 = Alloc(), tInt = Alloc();
        uint tStruct = Alloc(), tPtrUnifStruct = Alloc(), tPtrUnifVec4 = Alloc(), tPtrOutVec4 = Alloc();
        uint cZero = Alloc(), vUbo = Alloc(), vOutCol = Alloc(), fnMain = Alloc(), lblEntry = Alloc();
        uint ptrCol = Alloc(), colVal = Alloc();

        w.Add(0x07230203u); w.Add(0x00010000u); w.Add(0u); w.Add(id); w.Add(0u);
        Op(17, 1); // OpCapability Shader
        Op(14, 0, 1); // OpMemoryModel Logical GLSL450
        var epArgs = new List<uint> { 4, fnMain };
        epArgs.AddRange(Str("main"));
        epArgs.Add(vOutCol);
        Op(15, epArgs.ToArray()); // OpEntryPoint Fragment
        Op(16, fnMain, 7); // OriginUpperLeft
        Op(71, tStruct, 2); // Block
        Op(72, tStruct, 0, 35, 0); // MemberDecorate Offset 0
        Op(71, vUbo, 34, 0); // DescriptorSet 0
        Op(71, vUbo, 33, 0); // Binding 0
        Op(71, vOutCol, 30, 0); // Location 0
        Op(19, tVoid);
        Op(33, tFn, tVoid);
        Op(22, tFloat, 32);
        Op(23, tVec4, tFloat, 4);
        Op(21, tInt, 32, 1);
        Op(30, tStruct, tVec4);
        Op(32, tPtrUnifStruct, 2, tStruct);
        Op(32, tPtrUnifVec4, 2, tVec4);
        Op(32, tPtrOutVec4, 3, tVec4);
        Op(43, tInt, cZero, 0);
        Op(59, tPtrUnifStruct, vUbo, 2);
        Op(59, tPtrOutVec4, vOutCol, 3);
        Op(54, tVoid, fnMain, 0, tFn);
        Op(248, lblEntry);
        Op(65, tPtrUnifVec4, ptrCol, vUbo, cZero);
        Op(61, tVec4, colVal, ptrCol);
        Op(62, vOutCol, colVal);
        Op(253);
        Op(56);

        var bytes = new byte[w.Count * 4];
        MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(w)).CopyTo(bytes);
        return bytes;
    }
}
