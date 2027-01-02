#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class VulkanBackendCapabilitiesAndTranslationTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<(bool Available, string? Reason)> VulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: false);
        return (available, reason);
    });

    private static readonly Lazy<bool> D3D11Supported = new(static () =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());

    private bool EnsureVulkanAvailable()
    {
        var (available, reason) = VulkanAvailability.Value;
        if (available) return true;
        _output.WriteLine($"Skipping live Vulkan GPU test: {reason}");
        return false;
    }

    // -------------------------------------------------------------------------
    // 1. Vulkan ABI Struct Layout Verification (Vulkan 1.2 / Descriptor Indexing)
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanApi_DescriptorIndexingAndProperties2Structs_MatchSpecAbi()
    {
        if (IntPtr.Size != 8) return;

        Assert.Equal(840, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceProperties2>());
        Assert.Equal(96, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceDescriptorIndexingFeatures>());
        Assert.Equal(112, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceDescriptorIndexingProperties>());
        Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkDescriptorSetLayoutBindingFlagsCreateInfo>());
        Assert.Equal(32, Unsafe.SizeOf<VulkanApi.VkDescriptorSetVariableDescriptorCountAllocateInfo>());
    }

    // -------------------------------------------------------------------------
    // 2. Shader Format Detection, Validation & Deterministic Translation Cache
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanShaderTranslator_ValidatesSpirVAndPassesNativePayloadWithoutConversion()
    {
        int customCalls = 0;
        var translator = new VulkanShaderTranslator((_, _, _, _) =>
        {
            customCalls++;
            return [];
        });

        byte[] validVs = SpirVFactory.BuildPosUvIdxVertexShader();
        var resolved = translator.ResolveStage(validVs, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "main");
        Assert.Same(validVs, resolved.SpirV);
        Assert.Equal(PreviewShaderIrFormat.SpirV, resolved.SourceFormat);
        Assert.False(resolved.WasTranslated);
        Assert.False(resolved.FromCache);
        Assert.Equal(0, customCalls);
        Assert.Equal(1, translator.NativeSpirVCount);
        Assert.Equal(0, translator.TranslationCount);

        // Wrong stage execution model must be rejected explicitly before pipeline creation.
        Assert.Throws<InvalidDataException>(() =>
            translator.Resolve(validVs, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Pixel, "main"));

        // Missing entry point must be rejected explicitly.
        Assert.Throws<InvalidDataException>(() =>
            translator.Resolve(validVs, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "nonexistent_entry"));

        // Corrupt SPIR-V payloads must be rejected explicitly.
        byte[] misaligned = [0x03, 0x02, 0x23, 0x07, 0, 0];
        Assert.Throws<InvalidDataException>(() =>
            translator.Resolve(misaligned, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "main"));

        byte[] truncatedHeader = [0x03, 0x02, 0x23, 0x07, 0, 0, 1, 0, 0, 0, 0, 0];
        Assert.Throws<InvalidDataException>(() =>
            translator.Resolve(truncatedHeader, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "main"));

        byte[] badInstructionWordCount = (byte[])validVs.Clone();
        // Zero out the word count of the first instruction (word index 5).
        BinaryPrimitives.WriteUInt32LittleEndian(badInstructionWordCount.AsSpan(20, 4), 17u);
        Assert.Throws<InvalidDataException>(() =>
            translator.Resolve(badInstructionWordCount, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "main"));

        // Unsupported shader formats & malformed containers must fail explicitly.
        byte[] fakeDxil = [0x44, 0x58, 0x42, 0x43, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 48, 0, 0, 0, 1, 0, 0, 0, 36, 0, 0, 0, 0x44, 0x58, 0x49, 0x4C, 4, 0, 0, 0, 0, 0, 0, 0];
        Assert.Throws<NotSupportedException>(() =>
            translator.Resolve(fakeDxil, null, ShaderPreviewProgramKind.Vertex, "main"));

        byte[] glslNoVersion = Encoding.UTF8.GetBytes("void main() {}");
        Assert.Throws<NotSupportedException>(() =>
            translator.Resolve(glslNoVersion, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main"));

        byte[] glslInclude = Encoding.UTF8.GetBytes("#version 450\n#include \"common.glsl\"\nvoid main() {}");
        Assert.Throws<NotSupportedException>(() =>
            translator.Resolve(glslInclude, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main"));
    }

    [Fact]
    public void VulkanShaderTranslator_CacheKeysBySourceStageEntryPointAndTargetProfile_WithNoArtificialCap()
    {
        byte[] vsSpirV = SpirVFactory.BuildPosUvIdxVertexShader();
        byte[] fsSpirV = SpirVFactory.BuildSingleSamplerFragmentShader();
        int translateCalls = 0;

        var translator = new VulkanShaderTranslator((_, _, stage, _) =>
        {
            translateCalls++;
            return stage == ShaderPreviewProgramKind.Vertex ? (byte[])vsSpirV.Clone() : (byte[])fsSpirV.Clone();
        });

        var profile11 = VulkanShaderTargetProfile.DefaultVulkan11;
        var profile12Bindless = profile11 with { TargetApiVersion = VulkanApi.VK_API_VERSION_1_2, MaxSpirVVersion = 0x00010500u, SupportsBindlessTextures = true };
        var profile12NoCube = profile12Bindless with { SupportsImageCubeArray = false };

        byte[] glsl = Encoding.UTF8.GetBytes("#version 450\nvoid main() {}");

        // First translate: miss
        var r1 = translator.ResolveStage(glsl, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main", profile11);
        Assert.True(r1.WasTranslated);
        Assert.False(r1.FromCache);
        Assert.Equal(1, translateCalls);

        // Identical key: deterministic cache hit
        var r2 = translator.ResolveStage((byte[])glsl.Clone(), PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main", profile11);
        Assert.True(r2.WasTranslated);
        Assert.True(r2.FromCache);
        Assert.Same(r1.SpirV, r2.SpirV);
        Assert.Equal(1, translateCalls);
        Assert.Equal(1, translator.CacheHitCount);

        // Different stage: miss
        translator.ResolveStage(glsl, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Pixel, "main", profile11);
        Assert.Equal(2, translateCalls);

        // Different target Vulkan version / bindless profile: miss
        translator.ResolveStage(glsl, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main", profile12Bindless);
        Assert.Equal(3, translateCalls);

        // Different capability flag (ImageCubeArray): miss
        translator.ResolveStage(glsl, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main", profile12NoCube);
        Assert.Equal(4, translateCalls);

        // Verify zero artificial 256-entry eviction cap: cache 270 distinct shaders and verify all 270 hit.
        int callsBeforeBulk = translateCalls;
        for (int i = 0; i < 270; i++)
        {
            byte[] src = Encoding.UTF8.GetBytes($"#version 450\n// shader {i}\nvoid main() {{}}");
            translator.ResolveStage(src, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main", profile11);
        }
        Assert.Equal(callsBeforeBulk + 270, translateCalls);
        Assert.True(translator.CacheEntryCount >= 274);

        long hitsBefore = translator.CacheHitCount;
        for (int i = 0; i < 270; i++)
        {
            byte[] src = Encoding.UTF8.GetBytes($"#version 450\n// shader {i}\nvoid main() {{}}");
            var hit = translator.ResolveStage(src, PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main", profile11);
            Assert.True(hit.FromCache);
        }
        Assert.Equal(callsBeforeBulk + 270, translateCalls);
        Assert.Equal(hitsBefore + 270, translator.CacheHitCount);
    }

    // -------------------------------------------------------------------------
    // 3. Real Hardware Capability Gating, Explicit Failure & Fallback Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanPreviewDevice_RealCapabilityDetection_HonorsDisabledFeaturesWithExplicitErrorsAndPreservesFallback()
    {
        if (!EnsureVulkanAvailable()) return;

        const int size = 64;
        byte[] directReferencePixels;
        bool hwSupportsBindless;
        bool hwSupportsMdi;
        bool hwSupportsIndirectCount;
        bool hwSupportsPartial;

        // 3a. Probe real hardware capabilities (no artificial 1024 cap on bindless).
        using (var hwDevice = new VulkanPreviewDevice(forceSoftware: false))
        {
            var caps = hwDevice.Capabilities;
            hwSupportsBindless = caps.SupportsBindlessTextures;
            hwSupportsMdi = caps.SupportsMultiDrawIndirect;
            hwSupportsIndirectCount = caps.SupportsIndirectCount;
            hwSupportsPartial = caps.SupportsPartiallyBoundDescriptors;

            Assert.True(caps.SupportsNativeSpirV);
            Assert.True(caps.SupportsIndirectDrawing);
            if (hwSupportsBindless)
            {
                Assert.True(caps.MaxBindlessTextures > 0);
                _output.WriteLine($"Real hardware bindless limit: {caps.MaxBindlessTextures}, partial={hwSupportsPartial}, updateAfterBind={caps.SupportsUpdateAfterBindDescriptors}, varCount={caps.SupportsVariableDescriptorCount}");
            }

            directReferencePixels = RenderTiledQuads(hwDevice, size, drawCount: 8, useBindless: false, useMdi: false, out _);
        }

        // 3b. Disable MultiDrawIndirect on the logical device -> must fail explicitly on drawCount > 1, while non-MDI fallback matches bit-for-bit!
        using (var noMdiDevice = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false, DisableMultiDrawIndirect: true)))
        {
            Assert.False(noMdiDevice.Capabilities.SupportsMultiDrawIndirect);
            Assert.Equal(0u, noMdiDevice.Capabilities.MaxMultiDrawIndirectCount);
            Assert.False(noMdiDevice.Capabilities.SupportsIndirectCount);
            Assert.True(noMdiDevice.Capabilities.SupportsIndirectDrawing);

            using (noMdiDevice.EnterContextScope())
            {
                var args = noMdiDevice.CreateIndirectArgumentsBuffer(4);
                noMdiDevice.UpdateIndirectArgumentsBuffer(args, [6, 1, 0, 0, 0, 6, 1, 6, 0, 0]);
                var ex = Assert.Throws<NotSupportedException>(() => noMdiDevice.MultiDrawIndexedIndirect(args, 0, drawCount: 2));
                Assert.Contains("multiDrawIndirect", ex.Message, StringComparison.OrdinalIgnoreCase);
                noMdiDevice.DestroyIndirectArgumentsBuffer(args);
            }

            byte[] fallbackPx = RenderTiledQuads(noMdiDevice, size, drawCount: 8, useBindless: false, useMdi: false, out _);
            Assert.Equal(directReferencePixels, fallbackPx);
        }

        // 3c. Disable DrawIndirectCount only -> MultiDrawIndexedIndirectCount must fail explicitly!
        using (var noCountDevice = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false, DisableDrawIndirectCount: true)))
        {
            Assert.False(noCountDevice.Capabilities.SupportsIndirectCount);
            using (noCountDevice.EnterContextScope())
            {
                var args = noCountDevice.CreateIndirectArgumentsBuffer(2);
                var counter = noCountDevice.CreateComputeBuffer(1, sizeof(uint));
                var ex = Assert.Throws<NotSupportedException>(() => noCountDevice.MultiDrawIndexedIndirectCount(args, 0, counter, 0, 2));
                Assert.Contains("drawIndirectCount", ex.Message, StringComparison.OrdinalIgnoreCase);
                noCountDevice.DestroyComputeBuffer(counter);
                noCountDevice.DestroyIndirectArgumentsBuffer(args);
            }
        }

        // 3d. Disable Bindless / Descriptor Indexing -> bindless SPIR-V pipeline MUST fail explicitly (verifies OpCapability detection), non-bindless fallback matches bit-for-bit!
        using (var noBindlessDevice = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false, DisableBindlessTextures: true)))
        {
            Assert.False(noBindlessDevice.Capabilities.SupportsBindlessTextures);
            Assert.Equal(0, noBindlessDevice.Capabilities.MaxBindlessTextures);
            Assert.False(noBindlessDevice.Capabilities.SupportsPartiallyBoundDescriptors);
            Assert.False(noBindlessDevice.Capabilities.SupportsUpdateAfterBindDescriptors);
            Assert.False(noBindlessDevice.Capabilities.SupportsVariableDescriptorCount);

            using (noBindlessDevice.EnterContextScope())
            {
                byte[] vs = SpirVFactory.BuildPosUvIdxVertexShader();
                byte[] fsBindless = SpirVFactory.BuildBindlessSamplerFragmentShader();
                Assert.Throws<NotSupportedException>(() => noBindlessDevice.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: DummyStage(),
                    Fragment: DummyStage(),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
                    VertexAttributes: [new("POSITION", 0, 0, 3), new("TEXCOORD", 0, 12, 2), new("TEXCOORD", 1, 20, 1)],
                    VertexStride: 24,
                    NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, vs) { IsEngineInternal = true },
                    NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, fsBindless, RuntimeTextureCount: 4))));
            }

            byte[] fallbackPx = RenderTiledQuads(noBindlessDevice, size, drawCount: 8, useBindless: false, useMdi: false, out _);
            Assert.Equal(directReferencePixels, fallbackPx);
        }

        // 3e. Disable PartiallyBound descriptors -> sparse unbound slots MUST fail explicitly, while fully bound slots match bit-for-bit!
        if (hwSupportsBindless)
        {
            using var noPartialDevice = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false, DisablePartiallyBoundDescriptors: true));
            Assert.True(noPartialDevice.Capabilities.SupportsBindlessTextures);
            Assert.False(noPartialDevice.Capabilities.SupportsPartiallyBoundDescriptors);

            using (noPartialDevice.EnterContextScope())
            {
                var rt = noPartialDevice.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var vb = BuildTiledQuadGeometry(noPartialDevice, 4, out var ib, out _);
                var samp = noPartialDevice.CreateSampler(new PreviewSamplerDesc(0, 1));
                var tex0 = CreateSolidTexture(noPartialDevice, 255, 0, 0, 255);
                var pipe = CreateBindlessPipeline(noPartialDevice, runtimeTextureCount: 8);

                noPartialDevice.ClearColor(rt, NumericsVector4.Zero);
                noPartialDevice.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
                noPartialDevice.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
                noPartialDevice.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex0);
                noPartialDevice.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);

                // Slots 1..7 are unbound -> MUST fail explicitly when partially-bound descriptors are unavailable.
                Assert.Throws<InvalidOperationException>(() => noPartialDevice.DrawIndexed(6));
            }
        }

        _output.WriteLine($"Capability gating verified (hwBindless={hwSupportsBindless}, hwMdi={hwSupportsMdi}, hwIndirectCount={hwSupportsIndirectCount}, hwPartial={hwSupportsPartial}).");
    }

    // -------------------------------------------------------------------------
    // 4. Bindless Sparse Binding, Incremental Updates, Batching & MDI Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanPreviewDevice_BindlessSparseUpdateAfterBindAndMdi_MatchDirectDrawsWithZeroPerFrameOverhead()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        const int size = 128;
        const int drawCount = 32;

        // Direct 32 draws: verify batching & render-pass coalescing (1 submission, 1 GPU wait, 1 render pass, 0 draw-time pipelines)
        byte[] directPx = RenderTiledQuads(device, size, drawCount, useBindless: false, useMdi: false, out var directStats);
        Assert.Equal(1, directStats.Submissions);
        Assert.Equal(1, directStats.GpuWaits);
        Assert.Equal(1, directStats.RenderPassesBegun);
        Assert.Equal(drawCount, directStats.DrawCalls);
        Assert.Equal(0, directStats.PipelinesCreatedDuringDraw);
        Assert.Equal(0, directStats.FramebuffersCreated);
        Assert.Equal(0, directStats.ShaderTranslations);

        if (device.Capabilities.SupportsBindlessTextures && device.Capabilities.SupportsMultiDrawIndirect)
        {
            // Bindless + single MultiDrawIndexedIndirect (32 draws in 1 MDI call)
            byte[] mdiPx = RenderTiledQuads(device, size, drawCount, useBindless: true, useMdi: true, out var mdiStats);
            Assert.Equal(directPx, mdiPx);
            Assert.Equal(1, mdiStats.Submissions);
            Assert.Equal(1, mdiStats.GpuWaits);
            Assert.Equal(1, mdiStats.RenderPassesBegun);
            Assert.Equal(1, mdiStats.DrawCalls);
            Assert.Equal(1, mdiStats.MultiDrawIndirectCalls);
            Assert.Equal(drawCount, mdiStats.IndirectDrawsSubmitted);
            Assert.Equal(0, mdiStats.DescriptorSetsAllocated);
            Assert.Equal(0, mdiStats.BindlessDescriptorUpdates);
            Assert.Equal(0, mdiStats.PipelinesCreatedDuringDraw);

            // Sparse partial binding + incremental single-slot update check
            if (device.Capabilities.SupportsPartiallyBoundDescriptors)
            {
                using (device.EnterContextScope())
                {
                    var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                    var vb = BuildTiledQuadGeometry(device, 4, out var ib, out uint[] argsData);
                    var args = device.CreateIndirectArgumentsBuffer(4);
                    device.UpdateIndirectArgumentsBuffer(args, argsData);
                    var samp = device.CreateSampler(new PreviewSamplerDesc(0, 1));
                    GpuTextureHandle[] tex =
                    [
                        CreateSolidTexture(device, 250, 20, 20, 255),
                        CreateSolidTexture(device, 20, 250, 20, 255),
                        CreateSolidTexture(device, 20, 20, 250, 255),
                        CreateSolidTexture(device, 240, 240, 20, 255)
                    ];
                    var altTex2 = CreateSolidTexture(device, 250, 20, 250, 255);
                    // Runtime array has capacity 16, but only slots 0..3 are bound (slots 4..15 remain unbound via PARTIALLY_BOUND).
                    var pipe = CreateBindlessPipeline(device, runtimeTextureCount: 16);

                    device.ClearBindings();
                    device.ResetStats();
                    device.ClearColor(rt, NumericsVector4.Zero);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
                    device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
                    device.SetTextures(ShaderPreviewProgramKind.Pixel, 0, tex);
                    device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [samp, samp, samp, samp]);
                    device.MultiDrawIndexedIndirect(args, 0, 4);
                    byte[] frame1 = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
                    var stats1 = device.Stats;
                    Assert.Equal(4, stats1.BindlessDescriptorUpdates);
                    Assert.Equal(1, stats1.DescriptorSetsAllocated);

                    // Frame 2 with unchanged textures: 0 descriptor allocations, 0 bindless updates!
                    device.ResetStats();
                    device.ClearColor(rt, NumericsVector4.Zero);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
                    device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
                    device.SetTextures(ShaderPreviewProgramKind.Pixel, 0, tex);
                    device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [samp, samp, samp, samp]);
                    device.MultiDrawIndexedIndirect(args, 0, 4);
                    byte[] frame2 = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
                    var stats2 = device.Stats;
                    Assert.Equal(frame1, frame2);
                    Assert.Equal(0, stats2.DescriptorSetsAllocated);
                    Assert.Equal(0, stats2.BindlessDescriptorUpdates);
                    Assert.Equal(1, stats2.DescriptorSetsReused);

                    // Frame 3 mutating ONLY slot 2: exactly 1 incremental descriptor write, 0 set allocations!
                    device.ResetStats();
                    device.ClearColor(rt, NumericsVector4.Zero);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
                    device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, altTex2);
                    device.MultiDrawIndexedIndirect(args, 0, 4);
                    byte[] frame3 = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
                    var stats3 = device.Stats;
                    Assert.Equal(0, stats3.DescriptorSetsAllocated);
                    Assert.Equal(1, stats3.BindlessDescriptorUpdates);
                    Assert.NotEqual(frame1, frame3);

                    device.DestroyIndirectArgumentsBuffer(args);
                }
            }

            // MultiDrawIndexedIndirectCount parity vs direct subset draws
            if (device.Capabilities.SupportsIndirectCount)
            {
                using (device.EnterContextScope())
                {
                    var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                    var vb = BuildTiledQuadGeometry(device, 16, out var ib, out uint[] argsData);
                    var args = device.CreateIndirectArgumentsBuffer(16);
                    device.UpdateIndirectArgumentsBuffer(args, argsData);
                    var counterBuf = device.CreateComputeBuffer(1, sizeof(uint));
                    var srcCountBuf = device.CreateBuffer(MemoryMarshal.AsBytes(new uint[] { 7u }.AsSpan()), PreviewBufferKind.StructuredShaderResource);
                    // Populate GPU counter via CopyBufferRegion is Compute->Buffer; use a tiny SPIR-V compute shader to write count = 7.
                    byte[] writeCountCs = SpirVFactory.BuildWriteConstantU32ComputeShader(7u);
                    var csPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                        new ShaderPreviewComputeKernel("SetCount", "main", DummyStage(), 1, 1, 1, [new("Counter", 0, null)]),
                        NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, writeCountCs)));
                    device.BindComputePipeline(csPipe);
                    device.SetComputeOutput(0, counterBuf);
                    device.Dispatch(1, 1, 1);

                    var samp = device.CreateSampler(new PreviewSamplerDesc(0, 1));
                    var tex = CreatePaletteTextures(device, 4);
                    var pipe = CreateBindlessPipeline(device, runtimeTextureCount: 4);

                    device.ClearBindings();
                    device.ClearColor(rt, new NumericsVector4(0.1f, 0.1f, 0.1f, 1f));
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
                    device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
                    device.SetTextures(ShaderPreviewProgramKind.Pixel, 0, tex);
                    device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [samp, samp, samp, samp]);
                    device.MultiDrawIndexedIndirectCount(args, 0, counterBuf, 0, maxDrawCount: 16);
                    byte[] countMdiPx = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

                    device.ClearColor(rt, new NumericsVector4(0.1f, 0.1f, 0.1f, 1f));
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
                    device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
                    for (int d = 0; d < 7; d++) device.DrawIndexed(6, d * 6);
                    byte[] direct7Px = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

                    Assert.Equal(direct7Px, countMdiPx);
                    device.DestroyBuffer(srcCountBuf);
                    device.DestroyComputeBuffer(counterBuf);
                    device.DestroyIndirectArgumentsBuffer(args);
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. Built-in DXBC -> SPIR-V Translation & Native D3D11 Parity (Built-in, URP, HDRP, Compute)
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanPreviewDevice_DxbcBuiltInMaterials_MatchD3D11AndZeroPerFrameTranslation()
    {
        if (!EnsureVulkanAvailable()) return;

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
        var shaders = manager.ProjectIndex.GetHandles()
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();

        byte[] texels = new byte[32 * 32 * 4];
        for (int i = 0; i < 32 * 32; i++)
        {
            texels[4 * i + 0] = (byte)(i % 32 * 8);
            texels[4 * i + 1] = (byte)(i / 32 * 8);
            texels[4 * i + 2] = 96;
            texels[4 * i + 3] = 255;
        }

        foreach (string shaderName in new[] { "Fixture/Unlit", "Standard" })
        {
            var shader = shaders.Single(s => s.m_ParsedForm?.m_Name == shaderName);
            var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => { }, manager.ResolveHandle, default);
            var prepared = scene with
            {
                Values = new Dictionary<string, NumericsVector4>(scene.Values)
                {
                    ["_Tint"] = new(0.9f, 0.4f, 0.2f, 1f),
                    ["_Color"] = new(0.8f, 0.65f, 0.5f, 1f),
                    ["_Strength"] = NumericsVector4.One,
                    ["_MainTex_ST"] = new(1, 1, 0, 0)
                },
                Textures = new Dictionary<string, ShaderPreviewTexture>(scene.Textures)
                {
                    ["_MainTex"] = new(32, 32, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, texels, 1, 1, 1, 0)
                }
            };

            using var vk = new VulkanPreviewDevice(forceSoftware: false);
            using var vkRenderer = new ShaderPreviewRenderer(prepared, vk);
            var vkFrame1 = vkRenderer.Render(ShaderPreviewCamera.Default, default);

            // Off-frame translation must have happened at pipeline creation, NOT during subsequent frames.
            vk.ResetStats();
            var vkFrame2 = vkRenderer.Render(ShaderPreviewCamera.Default, default);
            var stats = vk.Stats;
            Assert.Equal(vkFrame1.RgbaPixels, vkFrame2.RgbaPixels);
            Assert.Equal(0, stats.ShaderTranslations);
            Assert.Equal(0, stats.PipelinesCreatedDuringDraw);
            Assert.Equal(0, stats.FramebuffersCreated);
            Assert.Equal(1, stats.Submissions);
            Assert.Equal(1, stats.GpuWaits);

            if (D3D11Supported.Value)
            {
                using var d3d = new D3D11PreviewDevice();
                using var d3dRenderer = new ShaderPreviewRenderer(prepared, d3d);
                var d3dFrame = d3dRenderer.Render(ShaderPreviewCamera.Default, default);
                var (mae, maxDiff) = ComputePixelDiff(d3dFrame.RgbaPixels, vkFrame1.RgbaPixels);
                _output.WriteLine($"DXBC [{shaderName}] Vulkan vs D3D11: MAE={mae:F4}, maxDiff={maxDiff}");
                Assert.True(mae < 0.05, $"Expected near-zero MAE for {shaderName}, got {mae:F4}");
                Assert.True(maxDiff <= 2, $"Expected maxDiff <= 2 for {shaderName}, got {maxDiff}");
            }
        }
    }

    [Fact]
    public void VulkanPreviewDevice_SceneRenderer_BuiltInUrpHdrpPostFxAndShadows_MatchD3D11()
    {
        if (!EnsureVulkanAvailable()) return;

        const int size = 128;
        var view = NumericsMatrix4x4.CreateLookAt(new NumericsVector3(0, 0.4f, 3.8f), NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 50f);
        var (v, p, eye) = ShaderPreviewRenderer.ConvertSceneCamera(view, proj, new NumericsVector3(0, 0.4f, 3.8f));

        var vertices = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-1, -1, 0, 1), new(0, 0, 1, 0), new(1, 0, 0, 1), NumericsVector4.One, new(0, 0, 0, 0)),
            new(new(1, -1, 0, 1), new(0, 0, 1, 0), new(1, 0, 0, 1), NumericsVector4.One, new(1, 0, 0, 0)),
            new(new(1, 1, 0, 1), new(0, 0, 1, 0), new(1, 0, 0, 1), NumericsVector4.One, new(1, 1, 0, 0)),
            new(new(-1, 1, 0, 1), new(0, 0, 1, 0), new(1, 0, 0, 1), NumericsVector4.One, new(0, 1, 0, 0))
        };
        uint[] indices = [0, 1, 2, 0, 2, 3];
        Scene3DShaderDraw[] draws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(2.5f, 2.5f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, -0.5f), ViewDepth: 4.3f, IsFallbackPbr: true),
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateScale(0.6f, 0.6f, 1f) * NumericsMatrix4x4.CreateTranslation(0f, 0f, 0.4f), ViewDepth: 3.4f, IsFallbackPbr: true)
        ];
        var baseMat = new FallbackPbrMaterialData(
            BaseColorLinear: new(0.35f, 0.45f, 0.65f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new(1, 1, 0, 0),
            Metallic: 0.1f,
            Smoothness: 0.55f,
            IsDoubleSided: true);
        var emissiveMat = new FallbackPbrMaterialData(
            BaseColorLinear: new(0.9f, 0.4f, 0.2f, 1f),
            EmissionColorLinear: new(4.0f, 2.5f, 1.0f, 1f),
            UvScaleOffset: new(1, 1, 0, 0),
            Metallic: 0.3f,
            Smoothness: 0.8f,
            IsDoubleSided: true);
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new(0.25f, -0.55f, -0.78f), NumericsVector3.One, 2.2f, 0f, true);
        var allLayers = new Scene3DCameraGrading(uint.MaxValue, null);

        var scenarios = new (string Name, Scene3DEnvironmentInfo Env, Scene3DShaderRenderOptions Opts)[]
        {
            ("BuiltIn_Shadows_Skybox", new Scene3DEnvironmentInfo { ActiveRenderPipeline = "BuiltIn" },
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = true }),
            ("URP_Bloom_ACES", new Scene3DEnvironmentInfo
                {
                    ActiveRenderPipeline = "URP",
                    CameraVolumes = new Scene3DCameraVolumeStack(true, allLayers, [new Scene3DColorVolume(1f, 0f, null, 0.1f, 5f, 5f, Scene3DTonemapping.Aces)
                    {
                        Bloom = new Scene3DUrpBloomOverride(true, 0.8f, 0.55f, 0.65f, 65472f, NumericsVector3.One)
                    }])
                },
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false }),
            ("HDRP_Bloom_ACES", new Scene3DEnvironmentInfo
                {
                    ActiveRenderPipeline = "HDRP",
                    HdrpVolumes = new Scene3DHdrpVolumeStack(null, [new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                        Bloom: new Scene3DHdrpBloomOverride(0.8f, 0.55f, 0.65f, NumericsVector3.One),
                        Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces))])
                },
                Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false })
        };

        foreach (var (name, env, opts) in scenarios)
        {
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye);

            using var vk = new VulkanPreviewDevice(forceSoftware: false);
            using var vkScene = new ShaderPreviewRenderer.SceneRenderer(vk);
            vkScene.SetFallbackMaterial(1, baseMat);
            vkScene.SetFallbackMaterial(2, emissiveMat);
            vkScene.AddMesh(1, vertices, indices);
            var vkFrame = vkScene.Render(draws, v, p, eye, size, size, 0f, CancellationToken.None, opts, lighting, 0.1f, 50f);

            if (D3D11Supported.Value)
            {
                using var d3d = new D3D11PreviewDevice();
                using var d3dScene = new ShaderPreviewRenderer.SceneRenderer(d3d);
                d3dScene.SetFallbackMaterial(1, baseMat);
                d3dScene.SetFallbackMaterial(2, emissiveMat);
                d3dScene.AddMesh(1, vertices, indices);
                var d3dFrame = d3dScene.Render(draws, v, p, eye, size, size, 0f, CancellationToken.None, opts, lighting, 0.1f, 50f);

                var (mae, maxDiff) = ComputePixelDiff(d3dFrame.RgbaPixels, vkFrame.RgbaPixels);
                _output.WriteLine($"SceneRenderer [{name}] Vulkan vs D3D11: MAE={mae:F4}, maxDiff={maxDiff}");
                Assert.True(mae < 0.05, $"Expected MAE < 0.05 for {name}, got {mae:F4}");
                Assert.True(maxDiff <= 2, $"Expected maxDiff <= 2 for {name}, got {maxDiff}");
            }
        }
    }

    [Fact]
    public void VulkanPreviewDevice_DxbcComputeShader_SrvUavSsboAndRwTexture_MatchesD3D11Exactly()
    {
        if (!EnsureVulkanAvailable() || !OperatingSystem.IsWindows()) return;

        const string csHlsl = """
            cbuffer Params : register(b0)
            {
                float4 ScaleBias;
            };
            StructuredBuffer<uint> InBuf : register(t0);
            RWStructuredBuffer<uint> OutBuf : register(u0);
            RWTexture2D<float4> OutTex : register(u1);

            [numthreads(8, 8, 1)]
            void CSMain(uint3 id : SV_DispatchThreadID)
            {
                uint idx = id.y * 32u + id.x;
                uint v = InBuf[idx];
                uint o = v * 3u + 7u;
                OutBuf[idx] = o;
                float r = saturate((float)id.x / 31.0 * ScaleBias.x + ScaleBias.z);
                float g = saturate((float)id.y / 31.0 * ScaleBias.y + ScaleBias.w);
                float b = saturate((float)(OutBuf[idx] & 255u) / 255.0);
                OutTex[id.xy] = float4(r, g, b, 1.0);
            }
            """;

        byte[] csDxbc = CompileHlslDxbc(csHlsl, "CSMain", "cs_5_0");
        const int w = 32, h = 32;
        uint[] inputData = new uint[w * h];
        for (int i = 0; i < inputData.Length; i++) inputData[i] = (uint)(i * 17 + 5);
        var cbData = new NumericsVector4(0.8f, 0.9f, 0.1f, 0.05f);

        (byte[] Pixels, byte[] Ssbo) RunOn(IShaderPreviewDevice dev)
        {
            using (dev.EnterContextScope())
            {
                var cb = dev.CreateBuffer(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref cbData, 1)), PreviewBufferKind.Constant);
                var inBuf = dev.CreateBuffer(MemoryMarshal.AsBytes(inputData.AsSpan()), PreviewBufferKind.StructuredShaderResource, structureStride: sizeof(uint));
                var outBuf = dev.CreateComputeBuffer(w * h, sizeof(uint));
                var outTex = dev.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
                var kernel = new ShaderPreviewComputeKernel("DxbcCsTest", "CSMain", new ShaderPreviewStage(csDxbc, [], []), 8, 8, 1,
                    [new ShaderPreviewComputeOutput("OutBuf", 0, null), new ShaderPreviewComputeOutput("OutTex", 1, ShaderPreviewTextureDimension.Texture2D)]);
                var pipe = dev.CreateComputePipeline(new PreviewComputePipelineDesc(kernel));
                dev.ClearComputeOutput(outBuf);
                dev.ClearComputeOutput(outTex);
                dev.BindComputePipeline(pipe);
                dev.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, cb);
                dev.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, inBuf);
                dev.SetComputeOutput(0, outBuf);
                dev.SetComputeOutput(1, outTex);
                dev.Dispatch(w / 8u, h / 8u, 1u);
                byte[] px = dev.ReadPixels(outTex, w, h, PreviewTextureFormat.Rgba8Unorm);
                byte[] ssbo = dev is VulkanPreviewDevice vkDev ? vkDev.ReadComputeBuffer(outBuf) : [];
                return (px, ssbo);
            }
        }

        using var vk = new VulkanPreviewDevice(forceSoftware: false);
        var (vkPx, vkSsbo) = RunOn(vk);
        var vkUints = MemoryMarshal.Cast<byte, uint>(vkSsbo);
        Assert.Equal(w * h, vkUints.Length);
        for (int i = 0; i < vkUints.Length; i++)
        {
            Assert.Equal(inputData[i] * 3u + 7u, vkUints[i]);
        }

        if (D3D11Supported.Value)
        {
            using var d3d = new D3D11PreviewDevice();
            var (d3dPx, _) = RunOn(d3d);
            var (mae, maxDiff) = ComputePixelDiff(d3dPx, vkPx);
            _output.WriteLine($"DXBC Compute cs_5_0 Vulkan vs D3D11: MAE={mae:F4}, maxDiff={maxDiff}");
            Assert.Equal(0, maxDiff);
        }
    }

    [Fact]
    public void VulkanPreviewDevice_BindlessMdiOverlappingAlphaBlendAndDepth_PreservesDrawOrderAndVisualPrecision()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        if (!device.Capabilities.SupportsBindlessTextures || !device.Capabilities.SupportsMultiDrawIndirect)
        {
            return;
        }

        const int size = 64;
        using (device.EnterContextScope())
        {
            var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var ds = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource));
            var samp = device.CreateSampler(new PreviewSamplerDesc(0, 1));
            GpuTextureHandle[] tex =
            [
                CreateSolidTexture(device, 255, 0, 0, 255),   // opaque red background quad
                CreateSolidTexture(device, 0, 255, 0, 128),   // 50% green overlapping quad
                CreateSolidTexture(device, 0, 0, 255, 128),   // 50% blue overlapping quad (draw order matters for alpha blend!)
                CreateSolidTexture(device, 255, 255, 0, 255)  // deeper yellow quad that MUST be rejected by depth test
            ];

            // 5 overlapping quads:
            //   0..2: front-facing at z = 0.6 (red), 0.4 (50% green), 0.3 (50% blue) — order-sensitive alpha blend!
            //   3: front-facing deeper yellow at z = 0.8 — MUST be rejected by depth test!
            //   4: back-facing yellow at z = 0.1 — MUST be rejected by Back-face culling!
            float[] zs = [0.6f, 0.4f, 0.3f, 0.8f, 0.1f];
            int[] texMap = [0, 1, 2, 3, 3];
            var verts = new float[5 * 4 * 6];
            var indices = new uint[5 * 6];
            var argsData = new uint[5 * 5];
            for (int d = 0; d < 5; d++)
            {
                float z = zs[d];
                int vb = d * 24;
                verts[vb + 0] = -0.7f; verts[vb + 1] = -0.7f; verts[vb + 2] = z; verts[vb + 3] = 0; verts[vb + 4] = 0; verts[vb + 5] = texMap[d];
                verts[vb + 6] =  0.7f; verts[vb + 7] = -0.7f; verts[vb + 8] = z; verts[vb + 9] = 1; verts[vb + 10] = 0; verts[vb + 11] = texMap[d];
                verts[vb + 12] = 0.7f; verts[vb + 13] =  0.7f; verts[vb + 14] = z; verts[vb + 15] = 1; verts[vb + 16] = 1; verts[vb + 17] = texMap[d];
                verts[vb + 18] = -0.7f; verts[vb + 19] = 0.7f; verts[vb + 20] = z; verts[vb + 21] = 0; verts[vb + 22] = 1; verts[vb + 23] = texMap[d];
                int ib = d * 6;
                uint vbase = (uint)(d * 4);
                if (d == 4)
                {
                    // Reversed winding -> back-facing (must be culled by Cull.Back)
                    indices[ib + 0] = vbase; indices[ib + 1] = vbase + 1; indices[ib + 2] = vbase + 2;
                    indices[ib + 3] = vbase; indices[ib + 4] = vbase + 2; indices[ib + 5] = vbase + 3;
                }
                else
                {
                    // Front-facing winding in Vulkan NDC
                    indices[ib + 0] = vbase; indices[ib + 1] = vbase + 2; indices[ib + 2] = vbase + 1;
                    indices[ib + 3] = vbase; indices[ib + 4] = vbase + 3; indices[ib + 5] = vbase + 2;
                }
                int a = d * 5;
                argsData[a + 0] = 6; argsData[a + 1] = 1; argsData[a + 2] = (uint)ib; argsData[a + 3] = 0; argsData[a + 4] = 0;
            }

            var vbHandle = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
            var ibHandle = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);
            var args = device.CreateIndirectArgumentsBuffer(5);
            device.UpdateIndirectArgumentsBuffer(args, argsData);

            var blendState = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Back,
                ZWrite = true,
                ZTest = ShaderPreviewDepth.Less,
                Blend = true,
                Source = ShaderPreviewBlend.SrcAlpha,
                Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.Zero
            };
            PreviewVertexAttribute[] attrs = [new("POSITION", 0, 0, 3), new("TEXCOORD", 0, 12, 2), new("TEXCOORD", 1, 20, 1)];

            var directPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(), Fragment: DummyStage(), State: blendState, VertexAttributes: attrs, VertexStride: 24,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildPosUvIdxVertexShader()) { IsEngineInternal = true },
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildSingleSamplerFragmentShader())));

            var bindlessPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(), Fragment: DummyStage(), State: blendState, VertexAttributes: attrs, VertexStride: 24,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildPosUvIdxVertexShader()) { IsEngineInternal = true },
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildBindlessSamplerFragmentShader(), RuntimeTextureCount: 4)));

            // Non-optimized direct path
            device.ClearColor(rt, NumericsVector4.Zero);
            device.ClearDepth(ds, 1f);
            device.SetRenderPass(new PreviewRenderPassDesc(rt, ds, directPipe, 0, 0, size, size));
            device.SetGeometry(vbHandle, ibHandle, 24, PreviewPrimitiveTopology.TriangleList);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
            for (int d = 0; d < 5; d++)
            {
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex[texMap[d]]);
                device.DrawIndexed(6, d * 6);
            }
            byte[] directPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

            // Bindless + Multi-Draw Indirect path
            device.ClearColor(rt, NumericsVector4.Zero);
            device.ClearDepth(ds, 1f);
            device.SetRenderPass(new PreviewRenderPassDesc(rt, ds, bindlessPipe, 0, 0, size, size));
            device.SetGeometry(vbHandle, ibHandle, 24, PreviewPrimitiveTopology.TriangleList);
            device.SetTextures(ShaderPreviewProgramKind.Pixel, 0, tex);
            device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [samp, samp, samp, samp]);
            device.MultiDrawIndexedIndirect(args, 0, 5);
            byte[] mdiPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

            Assert.Equal(directPixels, mdiPixels);
            // Verify center pixel actually rendered blended RGB (not empty and not overwritten by deeper quad #3 yellow!)
            int center = (32 * size + 32) * 4;
            Assert.InRange(mdiPixels[center + 0], (byte)55, (byte)75);   // ~64 (red attenuated by green 50% then blue 50%)
            Assert.InRange(mdiPixels[center + 1], (byte)55, (byte)75);   // ~64 (green 50% attenuated by blue 50%)
            Assert.InRange(mdiPixels[center + 2], (byte)120, (byte)135); // ~128 (blue 50% on top)

            device.DestroyIndirectArgumentsBuffer(args);
        }
    }

    [Fact]
    public void VulkanDxbcTranslator_RejectsUnsupportedStageAndMalformedBytecodeExplicitly()
    {
        var translator = new VulkanShaderTranslator(VulkanShaderTargetProfile.DefaultVulkan11);
        // Valid minimal SM5.0 pixel DXBC container (only ret), passed as Vertex stage -> stage mismatch must throw InvalidDataException.
        uint[] psContainer = [0x43425844, 0, 0, 0, 0, 1, 56, 1, 36, 0x52444853, 12, 0x50, 3, 0x0100003e];
        byte[] psDxbc = MemoryMarshal.AsBytes(psContainer.AsSpan()).ToArray();
        Assert.Throws<InvalidDataException>(() => translator.Resolve(psDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));

        // Minimal SM5.0 geometry shader stage (type 2) now translates cleanly to Geometry SPIR-V.
        uint[] gsContainer = [0x43425844, 0, 0, 0, 0, 1, 56, 1, 36, 0x52444853, 12, 0x00020050, 3, 0x0100003e];
        byte[] gsDxbc = MemoryMarshal.AsBytes(gsContainer.AsSpan()).ToArray();
        byte[] gsSpirV = translator.Resolve(gsDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Geometry, "main");
        Assert.True(gsSpirV.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(gsSpirV) == 0x07230203u);

        // Unsupported DXIL container (DXIL FourCC without SHDR/SHEX) must throw NotSupportedException explicitly.
        uint[] dxilContainer = [0x43425844, 0, 0, 0, 0, 1, 56, 1, 36, 0x4C495844, 12, 0, 0, 0];
        byte[] dxilBytes = MemoryMarshal.AsBytes(dxilContainer.AsSpan()).ToArray();
        Assert.Throws<NotSupportedException>(() => translator.Resolve(dxilBytes, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Pixel, "main"));

        // Truncated/malformed container must fail explicitly.
        Assert.Throws<NotSupportedException>(() => translator.Resolve([0x44, 0x58, 0x42, 0x43, 0x00], PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Pixel, "main"));
    }

    [Fact]
    public void VulkanPreviewDevice_MultiSetUboAndBindlessOverwriteInSameBatch_PreservesTransientSetAndBufferSync()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        if (!device.Capabilities.SupportsBindlessTextures) return;

        const int size = 64;
        using (device.EnterContextScope())
        {
            var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var samp = device.CreateSampler(new PreviewSamplerDesc(0, 1));
            var texRed = CreateSolidTexture(device, 255, 0, 0, 255);
            var texYellow = CreateSolidTexture(device, 255, 255, 0, 255);
            var texGreen = CreateSolidTexture(device, 0, 255, 0, 255);
            var ubo = device.CreateBuffer(MemoryMarshal.AsBytes(new[] { new NumericsVector4(1f, 1f, 1f, 1f) }.AsSpan()), PreviewBufferKind.Constant, mutable: true);

            // Three side-by-side vertical strips in NDC: [-1,-0.33], [-0.33,0.33], [0.33,1]
            float[] xs = [-1f, -0.34f, -0.34f, 0.34f, 0.34f, 1f];
            var verts = new float[3 * 4 * 6];
            var indices = new uint[3 * 6];
            for (int d = 0; d < 3; d++)
            {
                float x0 = xs[d * 2], x1 = xs[d * 2 + 1];
                int vb = d * 24;
                verts[vb + 0] = x0; verts[vb + 1] = -1f; verts[vb + 2] = 0.5f; verts[vb + 3] = 0; verts[vb + 4] = 0; verts[vb + 5] = 0;
                verts[vb + 6] = x1; verts[vb + 7] = -1f; verts[vb + 8] = 0.5f; verts[vb + 9] = 1; verts[vb + 10] = 0; verts[vb + 11] = 0;
                verts[vb + 12] = x1; verts[vb + 13] = 1f; verts[vb + 14] = 0.5f; verts[vb + 15] = 1; verts[vb + 16] = 1; verts[vb + 17] = 0;
                verts[vb + 18] = x0; verts[vb + 19] = 1f; verts[vb + 20] = 0.5f; verts[vb + 21] = 0; verts[vb + 22] = 1; verts[vb + 23] = 0;
                int ib = d * 6;
                uint vbase = (uint)(d * 4);
                indices[ib + 0] = vbase; indices[ib + 1] = vbase + 1; indices[ib + 2] = vbase + 2;
                indices[ib + 3] = vbase; indices[ib + 4] = vbase + 2; indices[ib + 5] = vbase + 3;
            }

            var vbHandle = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
            var ibHandle = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);

            // Set 0 binding 0: transient UBO tint. Set 1 binding 0: persistent bindless runtime array (capacity 2).
            var pipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                VertexAttributes: [new("POSITION", 0, 0, 3), new("TEXCOORD", 0, 12, 2), new("TEXCOORD", 1, 20, 1)],
                VertexStride: 24,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildPosUvIdxVertexShader()) { IsEngineInternal = true },
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildSet0UboSet1BindlessFragmentShader(), RuntimeTextureCount: 2)));

            int set1Slot0 = VulkanPreviewDevice.PackDescriptorSlot(1, 0);
            int set1Slot1 = VulkanPreviewDevice.PackDescriptorSlot(1, 1);

            device.ClearColor(rt, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
            device.SetGeometry(vbHandle, ibHandle, 24, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ubo);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, set1Slot0, texRed);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, set1Slot1, texGreen);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, set1Slot0, samp);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, set1Slot1, samp);

            // Draw 1 (left strip): set 0 UBO=(1,1,1,1), set 1 slot 0=red -> (255, 0, 0, 255)
            device.DrawIndexed(6, 0);

            var beforeOverwrite = device.Stats;
            device.SetTexture(ShaderPreviewProgramKind.Pixel, set1Slot0, texYellow);
            device.DrawIndexed(6, 6);
            var afterOverwrite = device.Stats;
            Assert.Equal(beforeOverwrite.Submissions, afterOverwrite.Submissions);
            Assert.Equal(beforeOverwrite.GpuWaits, afterOverwrite.GpuWaits);
            Assert.Equal(1, device.BindlessSetVersions);

            // The original UBO and the earlier bindless version remain live in this batch.
            device.UpdateBuffer<NumericsVector4>(ubo, [new NumericsVector4(0.5f, 0.25f, 1f, 1f)]);
            device.DrawIndexed(6, 12);

            // Sample the unchanged slot from the new allocation before submission.
            var copiedTarget = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            for (int i = 5; i < verts.Length; i += 6) verts[i] = 1;
            var copiedVertices = device.CreateBuffer<float>(verts, PreviewBufferKind.Vertex, mutable: true);
            device.SetRenderPass(new PreviewRenderPassDesc(copiedTarget, default, pipe, 0, 0, size, size));
            device.SetGeometry(copiedVertices, ibHandle, 24, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6, 6);
            Assert.Equal(beforeOverwrite.Submissions, device.Stats.Submissions);

            byte[] pixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

            // Left strip (x=10, y=32): pure red (255, 0, 0, 255)
            int leftOff = (32 * size + 10) * 4;
            Assert.InRange(pixels[leftOff + 0], (byte)253, (byte)255);
            Assert.InRange(pixels[leftOff + 1], (byte)0, (byte)2);
            Assert.InRange(pixels[leftOff + 2], (byte)0, (byte)2);

            // Middle strip (x=32, y=32): untinted yellow (255, 255, 0, 255)
            int midOff = (32 * size + 32) * 4;
            Assert.InRange(pixels[midOff + 0], (byte)253, (byte)255);
            Assert.InRange(pixels[midOff + 1], (byte)253, (byte)255);
            Assert.InRange(pixels[midOff + 2], (byte)0, (byte)2);

            // Right strip (x=54, y=32): yellow * (0.5, 0.25, 1) = (128, 64, 0, 255)
            int rightOff = (32 * size + 54) * 4;
            Assert.InRange(pixels[rightOff + 0], (byte)125, (byte)130);
            Assert.InRange(pixels[rightOff + 1], (byte)61, (byte)66);
            Assert.InRange(pixels[rightOff + 2], (byte)0, (byte)2);
            var copied = device.ReadPixels(copiedTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(0, copied[midOff]);
            Assert.InRange(copied[midOff + 1], (byte)61, (byte)66);
            Assert.Equal(0, copied[midOff + 2]);
        }
    }

    [Fact]
    public void VulkanAsyncReadback_ParallelDrawsKeepEachFramesTexturesAndConstants()
    {
        if (!EnsureVulkanAvailable()) return;
        using var device = new VulkanPreviewDevice(forceSoftware: false);
        if (!device.Capabilities.SupportsBindlessTextures)
        {
            _output.WriteLine("This draw requires Vulkan descriptor indexing.");
            return;
        }
        _output.WriteLine(device.AdapterName);
        using var scope = device.EnterContextScope();
        const int size = 64;
        var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vb = BuildTiledQuadGeometry(device, 4, out var ib, out uint[] commands);
        var args = device.CreateIndirectArgumentsBuffer(4);
        device.UpdateIndirectArgumentsBuffer(args, commands);
        var red = CreateSolidTexture(device, 255, 0, 0, 255);
        var green = CreateSolidTexture(device, 0, 255, 0, 255);
        var sampler = device.CreateSampler(new PreviewSamplerDesc(0, 1));
        var tint = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
        var pipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: DummyStage(), Fragment: DummyStage(),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            VertexAttributes: [new("POSITION", 0, 0, 3), new("TEXCOORD", 0, 12, 2), new("TEXCOORD", 1, 20, 1)],
            VertexStride: 24,
            NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildPosUvIdxVertexShader()) { IsEngineInternal = true },
            NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV,
                SpirVFactory.BuildSet0UboSet1BindlessFragmentShader(), RuntimeTextureCount: 4)));
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
        device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, tint);
        for (int i = 0; i < 4; ++i)
            device.SetSampler(ShaderPreviewProgramKind.Pixel, VulkanPreviewDevice.PackDescriptorSlot(1, i), sampler);

        VulkanReadbackTicket Draw(GpuTextureHandle color)
        {
            for (int i = 0; i < 4; ++i)
                device.SetTexture(ShaderPreviewProgramKind.Pixel, VulkanPreviewDevice.PackDescriptorSlot(1, i), color);
            device.DrawIndexedIndirectParallel(args, byteOffset: 0, drawCount: 4, workers: 2);
            Assert.True(device.TryQueueRgba8Readback(rt, size, size, out var ticket));
            return ticket;
        }

        var pixels = new byte[size * size * 4];
        void Check(VulkanReadbackTicket ticket, byte r, byte g)
        {
            VulkanAsyncReadbackTests.Complete(device, ticket, pixels);
            for (int y = 16; y < size; y += 32)
            for (int x = 16; x < size; x += 32)
            {
                int offset = (y * size + x) * 4;
                Assert.InRange(Math.Abs(pixels[offset] - r), 0, 1);
                Assert.InRange(Math.Abs(pixels[offset + 1] - g), 0, 1);
            }
        }

        device.ResetStats();
        device.UpdateBuffer<NumericsVector4>(tint, [NumericsVector4.One]);
        var first = Draw(red);
        device.UpdateBuffer<NumericsVector4>(tint, [new(0.25f, 0.5f, 1, 1)]);
        var second = Draw(green);
        Check(second, 0, 128);
        // Reuse the first command slot before collecting its pixels, with no clear before the draw.
        var third = Draw(red);
        Check(first, 255, 0);
        Check(third, 64, 0);
        Assert.Equal(3, device.Stats.Submissions);
        Assert.Equal(0, device.Stats.GpuWaits);
    }

    [Fact]
    public void VulkanPreviewDevice_BackToBackDrawIndexedIndirectParallelInSameBatch_PreservesBothPasses()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        if (!device.Capabilities.SupportsBindlessTextures) return;

        const int size = 64;
        const int totalDraws = 8;
        using (device.EnterContextScope())
        {
            var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var vb = BuildTiledQuadGeometry(device, totalDraws, out var ib, out uint[] allArgs);
            var args = device.CreateIndirectArgumentsBuffer(totalDraws);
            device.UpdateIndirectArgumentsBuffer(args, allArgs);
            var samp = device.CreateSampler(new PreviewSamplerDesc(0, 1));
            var tex = CreatePaletteTextures(device, 4);
            var pipe = CreateBindlessPipeline(device, runtimeTextureCount: 4);

            // Direct reference rendering all 8 tiled quads
            device.ClearColor(rt, new NumericsVector4(0.05f, 0.05f, 0.08f, 1f));
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
            device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
            device.SetTextures(ShaderPreviewProgramKind.Pixel, 0, tex);
            device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [samp, samp, samp, samp]);
            for (int d = 0; d < totalDraws; d++) device.DrawIndexed(6, d * 6);
            byte[] directPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

            // Two back-to-back DrawIndexedIndirectParallel calls in the SAME batch before ReadPixels():
            // first 4 draws (offset 0), then second 4 draws (offset 4 * 20 bytes) with NO intervening Flush().
            device.ClearColor(rt, new NumericsVector4(0.05f, 0.05f, 0.08f, 1f));
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
            device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexedIndirectParallel(args, byteOffset: 0, drawCount: 4, workers: 2);
            device.DrawIndexedIndirectParallel(args, byteOffset: 4 * 20, drawCount: 4, workers: 2);
            byte[] parallelPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);

            Assert.Equal(directPixels, parallelPixels);
            device.DestroyIndirectArgumentsBuffer(args);
        }
    }

    [Fact]
    public void VulkanPreviewDevice_ReflectSpirV_RejectsDescriptorSet32()
    {
        if (!EnsureVulkanAvailable()) return;

        using var device = new VulkanPreviewDevice(forceSoftware: false);
        using (device.EnterContextScope())
        {
            byte[] badSetFs = SpirVFactory.BuildSingleSamplerFragmentShader(descriptorSet: 32u);
            Assert.Throws<InvalidDataException>(() => device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                VertexAttributes: [new("POSITION", 0, 0, 3), new("TEXCOORD", 0, 12, 2), new("TEXCOORD", 1, 20, 1)],
                VertexStride: 24,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildPosUvIdxVertexShader()) { IsEngineInternal = true },
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, badSetFs))));
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static ShaderPreviewStage DummyStage() => new([], [], []);

    private static GpuTextureHandle CreateSolidTexture(VulkanPreviewDevice device, byte r, byte g, byte b, byte a)
    {
        byte[] px = [r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a];
        return device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), px);
    }

    private static GpuTextureHandle[] CreatePaletteTextures(VulkanPreviewDevice device, int count)
    {
        var arr = new GpuTextureHandle[count];
        for (int t = 0; t < count; t++)
        {
            byte r = (byte)(40 + (t * 53) % 210);
            byte g = (byte)(230 - (t * 41) % 200);
            byte b = (byte)(70 + (t * 67) % 180);
            arr[t] = CreateSolidTexture(device, r, g, b, 255);
        }
        return arr;
    }

    private static GpuGraphicsPipelineHandle CreateBindlessPipeline(VulkanPreviewDevice device, int runtimeTextureCount)
    {
        return device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: DummyStage(),
            Fragment: DummyStage(),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
            VertexAttributes: [new("POSITION", 0, 0, 3), new("TEXCOORD", 0, 12, 2), new("TEXCOORD", 1, 20, 1)],
            VertexStride: 24,
            NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildPosUvIdxVertexShader()) { IsEngineInternal = true },
            NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildBindlessSamplerFragmentShader(), RuntimeTextureCount: runtimeTextureCount)));
    }

    private static GpuBufferHandle BuildTiledQuadGeometry(VulkanPreviewDevice device, int drawCount, out GpuBufferHandle ibHandle, out uint[] indirectArgs)
    {
        int cols = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(drawCount)));
        int rows = (drawCount + cols - 1) / cols;
        var verts = new float[drawCount * 4 * 6];
        var indices = new uint[drawCount * 6];
        indirectArgs = new uint[drawCount * 5];

        for (int d = 0; d < drawCount; d++)
        {
            int col = d % cols;
            int row = d / cols;
            float x0 = -1f + 2f * col / cols;
            float x1 = -1f + 2f * (col + 1) / cols;
            float y0 = -1f + 2f * row / rows;
            float y1 = -1f + 2f * (row + 1) / rows;
            float z = 0.2f + 0.5f * ((float)d / Math.Max(1, drawCount));
            float texIdx = d % 4;

            int vb = d * 24;
            verts[vb + 0] = x0; verts[vb + 1] = y0; verts[vb + 2] = z; verts[vb + 3] = 0; verts[vb + 4] = 0; verts[vb + 5] = texIdx;
            verts[vb + 6] = x1; verts[vb + 7] = y0; verts[vb + 8] = z; verts[vb + 9] = 1; verts[vb + 10] = 0; verts[vb + 11] = texIdx;
            verts[vb + 12] = x1; verts[vb + 13] = y1; verts[vb + 14] = z; verts[vb + 15] = 1; verts[vb + 16] = 1; verts[vb + 17] = texIdx;
            verts[vb + 18] = x0; verts[vb + 19] = y1; verts[vb + 20] = z; verts[vb + 21] = 0; verts[vb + 22] = 1; verts[vb + 23] = texIdx;

            int ib = d * 6;
            uint vbase = (uint)(d * 4);
            indices[ib + 0] = vbase; indices[ib + 1] = vbase + 1; indices[ib + 2] = vbase + 2;
            indices[ib + 3] = vbase; indices[ib + 4] = vbase + 2; indices[ib + 5] = vbase + 3;

            int a = d * 5;
            indirectArgs[a + 0] = 6;
            indirectArgs[a + 1] = 1;
            indirectArgs[a + 2] = (uint)ib;
            indirectArgs[a + 3] = 0;
            indirectArgs[a + 4] = 0;
        }

        ibHandle = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);
        return device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
    }

    private static byte[] RenderTiledQuads(VulkanPreviewDevice device, int size, int drawCount, bool useBindless, bool useMdi, out VulkanDeviceStats steadyStateStats)
    {
        using (device.EnterContextScope())
        {
            var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var ds = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource));
            var vb = BuildTiledQuadGeometry(device, drawCount, out var ib, out uint[] indirectArgs);
            var samp = device.CreateSampler(new PreviewSamplerDesc(0, 1));
            var tex = CreatePaletteTextures(device, 4);

            GpuGraphicsPipelineHandle pipe = useBindless
                ? CreateBindlessPipeline(device, runtimeTextureCount: 4)
                : device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: DummyStage(),
                    Fragment: DummyStage(),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
                    VertexAttributes: [new("POSITION", 0, 0, 3), new("TEXCOORD", 0, 12, 2), new("TEXCOORD", 1, 20, 1)],
                    VertexStride: 24,
                    NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildPosUvIdxVertexShader()) { IsEngineInternal = true },
                    NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVFactory.BuildSingleSamplerFragmentShader())));

            GpuIndirectBufferHandle indBuf = default;
            if (useMdi)
            {
                indBuf = device.CreateIndirectArgumentsBuffer(drawCount);
                device.UpdateIndirectArgumentsBuffer(indBuf, indirectArgs);
            }

            byte[] RunFrame()
            {
                device.ClearColor(rt, new NumericsVector4(0.05f, 0.05f, 0.08f, 1f));
                device.ClearDepth(ds, 1f);
                device.SetRenderPass(new PreviewRenderPassDesc(rt, ds, pipe, 0, 0, size, size));
                device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
                if (useBindless)
                {
                    device.SetTextures(ShaderPreviewProgramKind.Pixel, 0, tex);
                    device.SetSamplers(ShaderPreviewProgramKind.Pixel, 0, [samp, samp, samp, samp]);
                    if (useMdi) device.MultiDrawIndexedIndirect(indBuf, 0, drawCount);
                    else for (int d = 0; d < drawCount; d++) device.DrawIndexed(6, d * 6);
                }
                else
                {
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                    for (int d = 0; d < drawCount; d++)
                    {
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex[d % 4]);
                        device.DrawIndexed(6, d * 6);
                    }
                }
                return device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
            }

            // Warmup frame 1 (allocates framebuffer & persistent bindless set once)
            _ = RunFrame();

            // Measured steady-state frame 2
            device.ResetStats();
            byte[] pixels = RunFrame();
            steadyStateStats = device.Stats;

            if (indBuf.IsValid) device.DestroyIndirectArgumentsBuffer(indBuf);
            return pixels;
        }
    }

    private static (double Mae, int MaxDiff) ComputePixelDiff(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        int maxDiff = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            sum += d;
            if (d > maxDiff) maxDiff = d;
        }
        return ((double)sum / Math.Max(1, a.Length), maxDiff);
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] srcData, nuint srcDataSize, nint sourceName, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entrypoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out nint code, out nint errorMsgs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseProc(nint obj);

    private static byte[] CompileHlslDxbc(string hlsl, string entry, string target)
    {
        byte[] src = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(src, (nuint)src.Length, 0, 0, 0, entry, target, 0, 0, out nint code, out nint err);
        try
        {
            if (hr < 0 || code == 0)
            {
                string msg = err != 0 ? Encoding.UTF8.GetString(ReadComBlob(err)) : $"0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile({target}) failed: {msg}");
            }
            return ReadComBlob(code);
        }
        finally
        {
            ReleaseCom(err);
            ReleaseCom(code);
        }
    }

    private static byte[] ReadComBlob(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerProc>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeProc>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));
        nint ptr = getPtr(blob);
        int len = checked((int)getSize(blob));
        if (ptr == 0 || len == 0) return [];
        byte[] dst = new byte[len];
        Marshal.Copy(ptr, dst, 0, len);
        return dst;
    }

    private static void ReleaseCom(nint comPtr)
    {
        if (comPtr != 0)
        {
            nint vtbl = Marshal.ReadIntPtr(comPtr);
            var release = Marshal.GetDelegateForFunctionPointer<ComReleaseProc>(Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size));
            _ = release(comPtr);
        }
    }

    private sealed class MiniSpirVBuilder
    {
        private uint _nextId = 1;
        private readonly List<uint> _cap = new(), _mem = new(), _ep = new(), _em = new(), _dbg = new(), _ann = new(), _typ = new(), _fn = new();
        private uint AllocId() => _nextId++;
        private static void Emit(List<uint> t, uint op, params uint[] ops) { t.Add(((uint)(1 + ops.Length) << 16) | op); foreach (uint o in ops) t.Add(o); }
        private static uint[] Enc(string s) { var u = Encoding.UTF8.GetBytes(s); var r = new uint[(u.Length + 4) / 4]; u.CopyTo(MemoryMarshal.AsBytes(r.AsSpan())); return r; }
        public void Extension(string n) => Emit(_cap, 10, Enc(n));
        public void Capability(uint c) => Emit(_cap, 17, c);
        public void MemoryModel(uint a, uint m) => Emit(_mem, 14, a, m);
        public void EntryPoint(uint em, uint fn, string n, params uint[] iface) { var nw = Enc(n); var l = new List<uint> { em, fn }; l.AddRange(nw); l.AddRange(iface); Emit(_ep, 15, l.ToArray()); }
        public void ExecutionMode(uint fn, uint m, params uint[] lit) { var l = new List<uint> { fn, m }; l.AddRange(lit); Emit(_em, 16, l.ToArray()); }
        public void Name(uint t, string n) { var l = new List<uint> { t }; l.AddRange(Enc(n)); Emit(_dbg, 5, l.ToArray()); }
        public void Decorate(uint t, uint d, params uint[] lit) { var l = new List<uint> { t, d }; l.AddRange(lit); Emit(_ann, 71, l.ToArray()); }
        public void MemberDecorate(uint s, uint m, uint d, params uint[] lit) { var l = new List<uint> { s, m, d }; l.AddRange(lit); Emit(_ann, 72, l.ToArray()); }
        public uint TypeVoid() { uint id = AllocId(); Emit(_typ, 19, id); return id; }
        public uint TypeFunction(uint r) { uint id = AllocId(); Emit(_typ, 33, id, r); return id; }
        public uint TypeInt(uint w, uint s) { uint id = AllocId(); Emit(_typ, 21, id, w, s); return id; }
        public uint TypeFloat(uint w) { uint id = AllocId(); Emit(_typ, 22, id, w); return id; }
        public uint TypeVector(uint c, uint n) { uint id = AllocId(); Emit(_typ, 23, id, c, n); return id; }
        public uint TypeImage(uint st, uint dim, uint d, uint arr, uint ms, uint samp, uint fmt) { uint id = AllocId(); Emit(_typ, 25, id, st, dim, d, arr, ms, samp, fmt); return id; }
        public uint TypeSampledImage(uint img) { uint id = AllocId(); Emit(_typ, 27, id, img); return id; }
        public uint TypeRuntimeArray(uint e) { uint id = AllocId(); Emit(_typ, 29, id, e); return id; }
        public uint TypeStruct(params uint[] m) { uint id = AllocId(); var o = new uint[1 + m.Length]; o[0] = id; m.CopyTo(o, 1); Emit(_typ, 30, o); return id; }
        public uint TypePointer(uint sc, uint pt) { uint id = AllocId(); Emit(_typ, 32, id, sc, pt); return id; }
        public uint ConstantU32(uint ty, uint v) { uint id = AllocId(); Emit(_typ, 43, ty, id, v); return id; }
        public uint ConstantS32(uint ty, int v) { uint id = AllocId(); Emit(_typ, 43, ty, id, unchecked((uint)v)); return id; }
        public uint ConstantF32(uint ty, float v) { uint id = AllocId(); Emit(_typ, 43, ty, id, BitConverter.SingleToUInt32Bits(v)); return id; }
        public uint Variable(uint pt, uint sc) { uint id = AllocId(); Emit(_typ, 59, pt, id, sc); return id; }
        public uint Function(uint r, uint ft) { uint id = AllocId(); Emit(_fn, 54, r, id, 0, ft); return id; }
        public uint Label() { uint id = AllocId(); Emit(_fn, 248, id); return id; }
        public uint Load(uint rt, uint p) { uint id = AllocId(); Emit(_fn, 61, rt, id, p); return id; }
        public void Store(uint p, uint o) => Emit(_fn, 62, p, o);
        public uint AccessChain(uint rt, uint bp, params uint[] idx) { uint id = AllocId(); var o = new uint[3 + idx.Length]; o[0] = rt; o[1] = id; o[2] = bp; idx.CopyTo(o, 3); Emit(_fn, 65, o); return id; }
        public uint CompositeConstruct(uint rt, params uint[] c) { uint id = AllocId(); var o = new uint[2 + c.Length]; o[0] = rt; o[1] = id; c.CopyTo(o, 2); Emit(_fn, 80, o); return id; }
        public uint CompositeExtract(uint rt, uint c, uint i) { uint id = AllocId(); Emit(_fn, 81, rt, id, c, i); return id; }
        public uint ImageSampleImplicitLod(uint rt, uint si, uint coord) { uint id = AllocId(); Emit(_fn, 87, rt, id, si, coord); return id; }
        public uint ConvertFToU(uint rt, uint v) { uint id = AllocId(); Emit(_fn, 109, rt, id, v); return id; }
        public uint FMul(uint rt, uint a, uint b) { uint id = AllocId(); Emit(_fn, 133, rt, id, a, b); return id; }
        public void Return() => Emit(_fn, 253);
        public void FunctionEnd() => Emit(_fn, 56);
        public byte[] Build()
        {
            var w = new List<uint> { 0x07230203u, 0x00010000u, 0u, _nextId, 0u };
            w.AddRange(_cap); w.AddRange(_mem); w.AddRange(_ep); w.AddRange(_em);
            w.AddRange(_dbg); w.AddRange(_ann); w.AddRange(_typ); w.AddRange(_fn);
            var b = new byte[w.Count * 4];
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(w)).CopyTo(b);
            return b;
        }
    }

    private static class SpirVFactory
    {
        public static byte[] BuildPosUvIdxVertexShader()
        {
            var b = new MiniSpirVBuilder();
            b.Capability(1);
            b.MemoryModel(0, 1);
            uint tVoid = b.TypeVoid(), tFn = b.TypeFunction(tVoid), tFloat = b.TypeFloat(32), tInt = b.TypeInt(32, 1);
            uint tVec2 = b.TypeVector(tFloat, 2), tVec3 = b.TypeVector(tFloat, 3), tVec4 = b.TypeVector(tFloat, 4);
            uint tPerVert = b.TypeStruct(tVec4);
            b.Decorate(tPerVert, 2);
            b.MemberDecorate(tPerVert, 0, 11, 0);
            uint outPv = b.Variable(b.TypePointer(3, tPerVert), 3);
            uint inPos = b.Variable(b.TypePointer(1, tVec3), 1); b.Name(inPos, "in_POSITION0"); b.Decorate(inPos, 30, 0);
            uint inUv = b.Variable(b.TypePointer(1, tVec2), 1); b.Name(inUv, "in_TEXCOORD0"); b.Decorate(inUv, 30, 1);
            uint inIdx = b.Variable(b.TypePointer(1, tFloat), 1); b.Name(inIdx, "in_TEXCOORD1"); b.Decorate(inIdx, 30, 2);
            uint outUv = b.Variable(b.TypePointer(3, tVec2), 3); b.Decorate(outUv, 30, 0);
            uint outIdx = b.Variable(b.TypePointer(3, tFloat), 3); b.Decorate(outIdx, 30, 1); b.Decorate(outIdx, 14);
            uint c0 = b.ConstantS32(tInt, 0), c1f = b.ConstantF32(tFloat, 1f);
            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint pos = b.Load(tVec3, inPos);
            uint clip = b.CompositeConstruct(tVec4, b.CompositeExtract(tFloat, pos, 0), b.CompositeExtract(tFloat, pos, 1), b.CompositeExtract(tFloat, pos, 2), c1f);
            b.Store(b.AccessChain(b.TypePointer(3, tVec4), outPv, c0), clip);
            b.Store(outUv, b.Load(tVec2, inUv));
            b.Store(outIdx, b.Load(tFloat, inIdx));
            b.Return(); b.FunctionEnd();
            b.EntryPoint(0, main, "main", outPv, outUv, outIdx, inPos, inUv, inIdx);
            return b.Build();
        }

        public static byte[] BuildSingleSamplerFragmentShader(uint descriptorSet = 0u)
        {
            var b = new MiniSpirVBuilder();
            b.Capability(1);
            b.MemoryModel(0, 1);
            uint tVoid = b.TypeVoid(), tFn = b.TypeFunction(tVoid), tFloat = b.TypeFloat(32);
            uint tVec2 = b.TypeVector(tFloat, 2), tVec4 = b.TypeVector(tFloat, 4);
            uint tImg = b.TypeImage(tFloat, 1, 0, 0, 0, 1, 0), tSi = b.TypeSampledImage(tImg);
            uint texVar = b.Variable(b.TypePointer(0, tSi), 0); b.Decorate(texVar, 34, descriptorSet); b.Decorate(texVar, 33, 0);
            uint inUv = b.Variable(b.TypePointer(1, tVec2), 1); b.Decorate(inUv, 30, 0);
            uint inIdx = b.Variable(b.TypePointer(1, tFloat), 1); b.Decorate(inIdx, 30, 1); b.Decorate(inIdx, 14);
            uint outCol = b.Variable(b.TypePointer(3, tVec4), 3); b.Decorate(outCol, 30, 0);
            uint main = b.Function(tVoid, tFn);
            b.Label();
            b.Store(outCol, b.ImageSampleImplicitLod(tVec4, b.Load(tSi, texVar), b.Load(tVec2, inUv)));
            b.Return(); b.FunctionEnd();
            b.EntryPoint(4, main, "main", inUv, inIdx, outCol);
            b.ExecutionMode(main, 7);
            return b.Build();
        }

        public static byte[] BuildSet0UboSet1BindlessFragmentShader()
        {
            var b = new MiniSpirVBuilder();
            b.Capability(1);
            b.Capability(5301);
            b.Capability(5302);
            b.Capability(5307);
            b.Extension("SPV_EXT_descriptor_indexing");
            b.MemoryModel(0, 1);
            uint tVoid = b.TypeVoid(), tFn = b.TypeFunction(tVoid), tFloat = b.TypeFloat(32), tUint = b.TypeInt(32, 0), tInt = b.TypeInt(32, 1);
            uint tVec2 = b.TypeVector(tFloat, 2), tVec4 = b.TypeVector(tFloat, 4);
            uint tUbo = b.TypeStruct(tVec4); b.Decorate(tUbo, 2); b.MemberDecorate(tUbo, 0, 35, 0);
            uint uboVar = b.Variable(b.TypePointer(2, tUbo), 2); b.Decorate(uboVar, 34, 0); b.Decorate(uboVar, 33, 0);
            uint tImg = b.TypeImage(tFloat, 1, 0, 0, 0, 1, 0), tSi = b.TypeSampledImage(tImg);
            uint ptrSi = b.TypePointer(0, tSi);
            uint texArr = b.Variable(b.TypePointer(0, b.TypeRuntimeArray(tSi)), 0); b.Decorate(texArr, 34, 1); b.Decorate(texArr, 33, 0);
            uint inUv = b.Variable(b.TypePointer(1, tVec2), 1); b.Decorate(inUv, 30, 0);
            uint inIdx = b.Variable(b.TypePointer(1, tFloat), 1); b.Decorate(inIdx, 30, 1); b.Decorate(inIdx, 14);
            uint outCol = b.Variable(b.TypePointer(3, tVec4), 3); b.Decorate(outCol, 30, 0);
            uint c0i = b.ConstantS32(tInt, 0);
            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint idxU = b.ConvertFToU(tUint, b.Load(tFloat, inIdx)); b.Decorate(idxU, 5300);
            uint ptr = b.AccessChain(ptrSi, texArr, idxU); b.Decorate(ptr, 5300);
            uint si = b.Load(tSi, ptr); b.Decorate(si, 5300);
            uint sampled = b.ImageSampleImplicitLod(tVec4, si, b.Load(tVec2, inUv));
            uint tint = b.Load(tVec4, b.AccessChain(b.TypePointer(2, tVec4), uboVar, c0i));
            b.Store(outCol, b.FMul(tVec4, sampled, tint));
            b.Return(); b.FunctionEnd();
            b.EntryPoint(4, main, "main", inUv, inIdx, outCol);
            b.ExecutionMode(main, 7);
            return b.Build();
        }

        public static byte[] BuildBindlessSamplerFragmentShader()
        {
            var b = new MiniSpirVBuilder();
            b.Capability(1);
            b.Capability(5301);
            b.Capability(5302);
            b.Capability(5307);
            b.Extension("SPV_EXT_descriptor_indexing");
            b.MemoryModel(0, 1);
            uint tVoid = b.TypeVoid(), tFn = b.TypeFunction(tVoid), tFloat = b.TypeFloat(32), tUint = b.TypeInt(32, 0);
            uint tVec2 = b.TypeVector(tFloat, 2), tVec4 = b.TypeVector(tFloat, 4);
            uint tImg = b.TypeImage(tFloat, 1, 0, 0, 0, 1, 0), tSi = b.TypeSampledImage(tImg);
            uint ptrSi = b.TypePointer(0, tSi);
            uint texArr = b.Variable(b.TypePointer(0, b.TypeRuntimeArray(tSi)), 0); b.Decorate(texArr, 34, 0); b.Decorate(texArr, 33, 0);
            uint inUv = b.Variable(b.TypePointer(1, tVec2), 1); b.Decorate(inUv, 30, 0);
            uint inIdx = b.Variable(b.TypePointer(1, tFloat), 1); b.Decorate(inIdx, 30, 1); b.Decorate(inIdx, 14);
            uint outCol = b.Variable(b.TypePointer(3, tVec4), 3); b.Decorate(outCol, 30, 0);
            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint idxU = b.ConvertFToU(tUint, b.Load(tFloat, inIdx)); b.Decorate(idxU, 5300);
            uint ptr = b.AccessChain(ptrSi, texArr, idxU); b.Decorate(ptr, 5300);
            uint si = b.Load(tSi, ptr); b.Decorate(si, 5300);
            b.Store(outCol, b.ImageSampleImplicitLod(tVec4, si, b.Load(tVec2, inUv)));
            b.Return(); b.FunctionEnd();
            b.EntryPoint(4, main, "main", inUv, inIdx, outCol);
            b.ExecutionMode(main, 7);
            return b.Build();
        }

        public static byte[] BuildWriteConstantU32ComputeShader(uint value)
        {
            var b = new MiniSpirVBuilder();
            b.Capability(1);
            b.MemoryModel(0, 1);
            uint tVoid = b.TypeVoid(), tFn = b.TypeFunction(tVoid), tUint = b.TypeInt(32, 0), tInt = b.TypeInt(32, 1);
            uint tArr = b.TypeRuntimeArray(tUint); b.Decorate(tArr, 6, 4);
            uint tSsbo = b.TypeStruct(tArr); b.Decorate(tSsbo, 3); b.MemberDecorate(tSsbo, 0, 35, 0);
            uint ssboVar = b.Variable(b.TypePointer(2, tSsbo), 2); b.Decorate(ssboVar, 34, 0); b.Decorate(ssboVar, 33, 0);
            uint c0i = b.ConstantS32(tInt, 0), c0u = b.ConstantU32(tUint, 0u), cVal = b.ConstantU32(tUint, value);
            uint main = b.Function(tVoid, tFn);
            b.Label();
            b.Store(b.AccessChain(b.TypePointer(2, tUint), ssboVar, c0i, c0u), cVal);
            b.Return(); b.FunctionEnd();
            b.EntryPoint(5, main, "main");
            b.ExecutionMode(main, 17, 1, 1, 1);
            return b.Build();
        }
    }
}
