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
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class VulkanRenderDeviceTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly Lazy<(bool Available, string? Reason)> DefaultVulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: false);
        return (available, reason);
    });

    private static readonly Lazy<(bool Available, string? Reason)> SoftwareVulkanAvailability = new(static () =>
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware: true);
        return (available, reason);
    });

    private bool TryEnsureVulkanAvailable(bool forceSoftware)
    {
        var (available, reason) = forceSoftware
            ? SoftwareVulkanAvailability.Value
            : DefaultVulkanAvailability.Value;
        if (available)
        {
            return true;
        }

        _output.WriteLine($"Skipping Vulkan test (forceSoftware={forceSoftware}): {reason}");
        return false;
    }

    // -------------------------------------------------------------------------
    // Architecture Hygiene, ABI & Context Lifecycle Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void VulkanServices_HaveZeroAvaloniaOrOpenTkImports()
    {
        var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        var vulkanDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Vulkan");
        var files = Directory.GetFiles(vulkanDir, "*.cs");
        Assert.Contains(files, file => Path.GetFileName(file) == "VulkanPreviewDevice.cs");

        foreach (var file in files)
        {
            string source = File.ReadAllText(file);
            Assert.DoesNotContain("using Avalonia", source, StringComparison.Ordinal);
            Assert.DoesNotContain("using OpenTK", source, StringComparison.Ordinal);
            Assert.DoesNotContain("OpenTK.Graphics", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void VulkanShaderTranslator_DetectsPayloadAndCachesBySourceAndStage()
    {
        int calls = 0;
        byte[] vertex = SpirVTestShaders.BuildPosUvVertexShader();
        var translator = new VulkanShaderTranslator((_, _, kind) =>
        {
            calls++;
            return kind == ShaderPreviewProgramKind.Vertex ? vertex : SpirVTestShaders.BuildMrtTwoTargetFragmentShader();
        });
        Assert.Same(vertex, translator.Resolve(vertex, null, ShaderPreviewProgramKind.Vertex, "main"));
        Assert.Equal(0, calls);
        byte[] glsl = "#version 450\nvoid main() {}"u8.ToArray();
        translator.Resolve(glsl, null, ShaderPreviewProgramKind.Vertex, "main");
        translator.Resolve(glsl.ToArray(), PreviewShaderIrFormat.GlslCore, ShaderPreviewProgramKind.Vertex, "main");
        Assert.Equal(1, calls);
        translator.Resolve(glsl, null, ShaderPreviewProgramKind.Pixel, "main");
        Assert.Equal(2, calls);
        // SM 5.0 pixel program containing a single ret instruction.
        uint[] container = [0x43425844, 0, 0, 0, 0, 1, 56, 1, 36, 0x52444853, 12, 0x50, 3, 0x0100003e];
        byte[] dxbc = MemoryMarshal.AsBytes(container.AsSpan()).ToArray();
        Assert.Throws<InvalidDataException>(() => translator.Resolve(dxbc, null, ShaderPreviewProgramKind.Vertex, "main"));
        translator.Resolve(dxbc, null, ShaderPreviewProgramKind.Pixel, "main");
        translator.Resolve(dxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Pixel, "main");
        Assert.Equal(3, calls);
        Assert.Throws<InvalidDataException>(() => translator.Resolve(vertex, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));
        Assert.Throws<NotSupportedException>(() => translator.Resolve("DXBC"u8.ToArray(), null, ShaderPreviewProgramKind.Vertex, "main"));
    }

    [Fact]
    public void VulkanApi_StructSizesMatchSpecAbi()
    {
        if (IntPtr.Size != 8)
        {
            return;
        }

        Assert.Equal(48, Unsafe.SizeOf<VulkanApi.VkApplicationInfo>());
        Assert.Equal(64, Unsafe.SizeOf<VulkanApi.VkInstanceCreateInfo>());
        Assert.Equal(824, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceProperties>());
        Assert.Equal(504, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceLimits>());
        Assert.Equal(208, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceVulkan12Features>());
        Assert.Equal(56, Unsafe.SizeOf<VulkanApi.VkCommandBufferInheritanceInfo>());
        Assert.Equal(220, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceFeatures>());
        Assert.Equal(520, Unsafe.SizeOf<VulkanApi.VkPhysicalDeviceMemoryProperties>());
        Assert.Equal(72, Unsafe.SizeOf<VulkanApi.VkDeviceCreateInfo>());
        Assert.Equal(144, Unsafe.SizeOf<VulkanApi.VkGraphicsPipelineCreateInfo>());
        Assert.Equal(96, Unsafe.SizeOf<VulkanApi.VkComputePipelineCreateInfo>());
        Assert.Equal(64, Unsafe.SizeOf<VulkanApi.VkWriteDescriptorSet>());
        Assert.Equal(64, Unsafe.SizeOf<VulkanApi.VkRenderPassCreateInfo>());
        Assert.Equal(64, Unsafe.SizeOf<VulkanApi.VkFramebufferCreateInfo>());
        Assert.Equal(72, Unsafe.SizeOf<VulkanApi.VkImageMemoryBarrier>());
        Assert.Equal(56, Unsafe.SizeOf<VulkanApi.VkBufferImageCopy>());
        Assert.Equal(16, Unsafe.SizeOf<VulkanApi.VkClearValue>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VulkanContext_CreatesHeadlessDeviceAndShaderModuleAcrossThreads(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        Assert.True(VulkanPreviewDevice.IsAvailable(out string? reason, forceSoftware),
            $"Expected Vulkan (forceSoftware={forceSoftware}) to be available: {reason}");

        using var ctx = VulkanContext.Create(forceSoftware);
        var caps = ctx.Capabilities;
        _output.WriteLine($"Vulkan (forceSoftware={forceSoftware}): API {caps.ApiMajor}.{caps.ApiMinor}.{caps.ApiPatch}, " +
            $"Type={caps.DeviceType}, Software={caps.IsSoftwareRenderer}, Compute={caps.SupportsCompute}, " +
            $"BC={caps.SupportsTextureCompressionBc}, MaxMSAA={caps.MaxMsaaSamples}, MaxColorAttachments={caps.MaxColorAttachments}");

        Assert.True(caps.ApiMajor >= 1);
        Assert.False(string.IsNullOrWhiteSpace(caps.DeviceName));
        if (forceSoftware)
        {
            Assert.True(caps.IsSoftwareRenderer);
        }

        byte[] vsSpirV = SpirVTestShaders.BuildPassThroughVertexShader();
        ulong module = await Task.Run(() =>
        {
            using (ctx.EnterScope())
            {
                ulong mod = ctx.CreateShaderModule(vsSpirV);
                Assert.NotEqual(0UL, mod);
                ctx.DestroyShaderModule(mod);
                return mod;
            }
        });
        Assert.NotEqual(0UL, module);
    }

    [Fact]
    public void VulkanContext_SoftwareEnvVarForcesSoftwareDevice()
    {
        if (!TryEnsureVulkanAvailable(forceSoftware: false))
        {
            return;
        }

        bool hasSoftwareDevice = SoftwareVulkanAvailability.Value.Available;
        string? previous = Environment.GetEnvironmentVariable(VulkanContext.ForceSoftwareEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(VulkanContext.ForceSoftwareEnvVar, "1");
            if (hasSoftwareDevice)
            {
                using var ctx = VulkanContext.Create();
                Assert.True(ctx.Capabilities.IsSoftwareRenderer,
                    $"Expected {VulkanContext.ForceSoftwareEnvVar}=1 to select software Vulkan device.");
            }
            else
            {
                var ex = Assert.Throws<PlatformNotSupportedException>(() => VulkanContext.Create());
                Assert.Contains("software", ex.Message, StringComparison.OrdinalIgnoreCase);
                _output.WriteLine($"Verified {VulkanContext.ForceSoftwareEnvVar}=1 rejected non-software GPU: {ex.Message}");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(VulkanContext.ForceSoftwareEnvVar, previous);
        }
    }

    [Fact]
    public void VulkanPreview_AndroidMaterialUsesSerializedVertexChannels()
    {
        bool software = GraphicsTestProfile.Software;
        Assert.True(TryEnsureVulkanAvailable(software));
        using var route = GraphicsRouting.Push(GraphicsRouting.Current with { Backend = ShaderPreviewBackendKind.Vulkan });
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/Android/lz4/fixture"));
        var shader = manager.ProjectIndex.GetHandles().Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .Single(s => s.m_ParsedForm?.m_Name == "Fixture/Unlit");
        var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => { }, manager.ResolveHandle, default);
        var draw = Assert.Single(scene.Operations.OfType<ShaderPreviewDraw>());
        Assert.Equal(4, draw.Pass.Vertex.VertexChannels![1]);
        byte[] texels = new byte[32 * 32 * 4];
        for (int i = 0; i < 32 * 32; i++)
        {
            texels[4 * i] = (byte)(i % 32 * 8);
            texels[4 * i + 1] = (byte)(i / 32 * 8);
            texels[4 * i + 3] = 255;
        }
        var values = new Dictionary<string, NumericsVector4>(scene.Values)
        {
            ["_Tint"] = NumericsVector4.One, ["_Strength"] = NumericsVector4.One, ["_MainTex_ST"] = new(1, 1, 0, 0)
        };
        var textures = new Dictionary<string, ShaderPreviewTexture>(scene.Textures)
        {
            ["_MainTex"] = new(32, 32, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, texels, 1, 1, 1, 0)
        };
        var factory = new ShaderPreviewRendererFactory(getOverrideSetting: static () => "vulkan");
        using var renderer = factory.Create(scene with { Values = values, Textures = textures });
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, renderer.BackendKind);
        var frame = renderer.Render(ShaderPreviewCamera.Default, default);
        // A normal mistaken for UV clamps three quadrants to the texture border.
        foreach (int x in new[] { 128, 256 })
        foreach (int y in new[] { 128, 256 })
        {
            int offset = (y * frame.Width + x) * 4;
            Assert.InRange(frame.RgbaPixels[offset + 1], (byte)20, (byte)230);
            Assert.Equal(0, frame.RgbaPixels[offset + 2]);
        }
    }

    [Fact]
    public void ShaderPreviewRendererFactory_RegistersVulkanAndHonorsOverride()
    {
        if (!TryEnsureVulkanAvailable(forceSoftware: false))
        {
            return;
        }

        var backends = ShaderPreviewRendererFactory.GetRegisteredBackends();
        Assert.Contains(backends, b => b.Kind == ShaderPreviewBackendKind.Vulkan);

        var factory = new ShaderPreviewRendererFactory(getOverrideSetting: static () => "vulkan");
        Assert.True(factory.IsAvailable);
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, factory.PreferredBackend);
        Assert.Equal("Vulkan", factory.PreferredBackendName);

        var aliasFactory = new ShaderPreviewRendererFactory(getOverrideSetting: static () => "vk");
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, aliasFactory.PreferredBackend);
    }

    // -------------------------------------------------------------------------
    // Zero-Conversion Native SPIR-V Graphics Feature Matrix (HW + Software)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_ZeroConversionSpirV_UboAndSeparateImageSamplerQuad(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, device.BackendKind);
        Assert.True(device.Capabilities.SupportsNativeSpirV);
        Assert.True(device.Capabilities.SupportsSeparateSamplers);

        using (device.EnterContextScope())
        {
            const int size = 64;
            var colorTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

            // 2x2 texture: top-left=red, top-right=green, bottom-left=blue, bottom-right=white
            byte[] texPixels =
            [
                255,   0,   0, 255,    0, 255,   0, 255,
                  0,   0, 255, 255,  255, 255, 255, 255
            ];
            var texture = device.CreateTexture(
                new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                texPixels);
            var sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));

            // UBO tint (0.5, 1.0, 0.5, 1.0)
            float[] tint = [0.5f, 1.0f, 0.5f, 1.0f];
            var ubo = device.CreateBuffer(MemoryMarshal.AsBytes(tint.AsSpan()), PreviewBufferKind.Constant, mutable: true);

            // Fullscreen quad (pos.xyz + uv.xy)
            float[] verts =
            [
                -1f, -1f, 0f, 0f, 0f,
                 1f, -1f, 0f, 1f, 0f,
                 1f,  1f, 0f, 1f, 1f,
                -1f,  1f, 0f, 0f, 1f
            ];
            uint[] indices = [0, 1, 2, 0, 2, 3];
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);

            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                VertexAttributes:
                [
                    new PreviewVertexAttribute("POSITION", 0, 0, 3),
                    new PreviewVertexAttribute("TEXCOORD", 0, 12, 2)
                ],
                VertexStride: 20,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosUvVertexShader()),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildUboSeparateTextureFragmentShader())));

            device.ClearColor(colorTarget, new NumericsVector4(0, 0, 0, 1));
            device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, default, pipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, 20, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ubo);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, texture);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, sampler);
            device.DrawIndexed(6);

            byte[] pixels = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(size * size * 4, pixels.Length);

            // Top-left quadrant: red * (0.5, 1, 0.5, 1) -> (~128, 0, 0, 255)
            AssertPixelApprox(pixels, size, 16, 16, 128, 0, 0, 255, tolerance: 4);
            // Top-right quadrant: green * (0.5, 1, 0.5, 1) -> (0, 255, 0, 255)
            AssertPixelApprox(pixels, size, 48, 16, 0, 255, 0, 255, tolerance: 4);
            // Bottom-left quadrant: blue * (0.5, 1, 0.5, 1) -> (0, 0, ~128, 255)
            AssertPixelApprox(pixels, size, 16, 48, 0, 0, 128, 255, tolerance: 4);
            // Bottom-right quadrant: white * (0.5, 1, 0.5, 1) -> (~128, 255, ~128, 255)
            AssertPixelApprox(pixels, size, 48, 48, 128, 255, 128, 255, tolerance: 4);

            if (device.Capabilities.SupportsMultiDrawIndirect)
            {
                var args = device.CreateIndirectArgumentsBuffer(3);
                Assert.Throws<ArgumentOutOfRangeException>(() => device.MultiDrawIndexedIndirect(args, 0, 2));
                device.UpdateIndirectArgumentsBuffer(args, [0, 0, 0, 0, 0, 3, 1, 0, 0, 0, 3, 1, 3, 0, 0]);
                Assert.Throws<ArgumentOutOfRangeException>(() => device.MultiDrawIndexedIndirect(args, 4, 2));
                device.ClearColor(colorTarget, NumericsVector4.Zero);
                device.MultiDrawIndexedIndirect(args, 20, 2);
                Assert.Equal(pixels, device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm));
                device.ClearColor(colorTarget, NumericsVector4.Zero);
                device.DrawIndexedIndirectParallel(args, 20, 2, 2);
                Assert.Equal(pixels, device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm));
                _output.WriteLine("Secondary command buffers match the direct draw.");
                if (device.Capabilities.SupportsIndirectCount && device.Capabilities.SupportsCompute)
                {
                    var counts = device.CreateComputeBuffer(256, sizeof(uint));
                    var image = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource));
                    var kernel = new ShaderPreviewComputeKernel("Count", "main", DummyStage(), 4, 4, 1,
                        [new ShaderPreviewComputeOutput("OutTex", 0, ShaderPreviewTextureDimension.Texture2D),
                         new ShaderPreviewComputeOutput("OutBuf", 1, null)]);
                    device.BindComputePipeline(device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel,
                        NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildComputeRwImageAndSsboShader()))));
                    device.SetComputeOutput(0, image);
                    device.SetComputeOutput(1, counts);
                    device.Dispatch(4, 4, 1);
                    device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, default, pipeline, 0, 0, size, size));
                    device.SetGeometry(vb, ib, 20, PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ubo);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, texture);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, sampler);
                    device.ClearColor(colorTarget, NumericsVector4.Zero);
                    device.MultiDrawIndexedIndirectCount(args, 20, counts, 0, 2);
                    Assert.False(pixels.AsSpan().SequenceEqual(device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm)));
                    device.MultiDrawIndexedIndirectCount(args, 20, counts, sizeof(uint), 2);
                    Assert.Equal(pixels, device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm));
                    _output.WriteLine("GPU counters selected one and two draws without CPU readback.");
                }
                device.DestroyIndirectArgumentsBuffer(args);
                _output.WriteLine("Multi-draw pixels match the direct draw.");
            }

            // Mutate UBO and re-draw to verify UpdateBuffer works live
            float[] tint2 = [1.0f, 0.25f, 1.0f, 1.0f];
            device.UpdateBuffer(ubo, MemoryMarshal.AsBytes(tint2.AsSpan()));
            device.DrawIndexed(6);
            byte[] pixels2 = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(pixels2, size, 16, 16, 255, 0, 0, 255, tolerance: 4);
            AssertPixelApprox(pixels2, size, 48, 16, 0, 64, 0, 255, tolerance: 4);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_CombinedImageSamplerAndA8UnormSwizzle(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        using (device.EnterContextScope())
        {
            const int size = 32;
            var colorTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

            byte[] a8Data = [200, 200, 200, 200];
            var a8Tex = device.CreateTexture(
                new PreviewTextureDesc(2, 2, PreviewTextureFormat.A8Unorm, PreviewTextureUsage.ShaderResource),
                a8Data);
            var sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));

            // Direct ReadPixels on A8Unorm must also reflect (0, 0, 0, A) swizzle
            byte[] directA8 = device.ReadPixels(a8Tex, 2, 2, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(directA8, 2, 0, 0, 0, 0, 0, 200, tolerance: 1);

            float[] verts =
            [
                -1f, -1f, 0f, 0f, 0f,
                 1f, -1f, 0f, 1f, 0f,
                 1f,  1f, 0f, 1f, 1f,
                -1f,  1f, 0f, 0f, 1f
            ];
            uint[] indices = [0, 1, 2, 0, 2, 3];
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);

            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                VertexAttributes:
                [
                    new PreviewVertexAttribute("POSITION", 0, 0, 3),
                    new PreviewVertexAttribute("TEXCOORD", 0, 12, 2)
                ],
                VertexStride: 20,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosUvVertexShader()),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildCombinedImageSamplerFragmentShader())));

            device.ClearColor(colorTarget, new NumericsVector4(1, 1, 1, 1));
            device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, default, pipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, 20, PreviewPrimitiveTopology.TriangleList);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, a8Tex);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            device.DrawIndexed(6);

            byte[] pixels = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            // VkComponentMapping { ZERO, ZERO, ZERO, R } must sample as (0, 0, 0, 200)
            AssertPixelApprox(pixels, size, 16, 16, 0, 0, 0, 200, tolerance: 2);
            if (device.Capabilities.MaxBindlessTextures >= 2)
            {
                var arrayPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: DummyStage(), Fragment: DummyStage(),
                    State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                    VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3), new PreviewVertexAttribute("TEXCOORD", 0, 12, 2)],
                    VertexStride: 20,
                    NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosUvVertexShader()),
                    NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV,
                        SpirVTestShaders.BuildCombinedImageSamplerFragmentShader(runtimeArray: true), RuntimeTextureCount: 2)));
                device.ClearColor(colorTarget, NumericsVector4.One);
                device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, default, arrayPipeline, 0, 0, size, size));
                device.SetGeometry(vb, ib, 20, PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, device.CreateTexture(
                    new PreviewTextureDesc(1, 1, PreviewTextureFormat.A8Unorm, PreviewTextureUsage.ShaderResource), new byte[] { 20 }));
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, a8Tex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, sampler);
                device.DrawIndexed(6);
                Assert.Equal(pixels, device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm));
                _output.WriteLine("Runtime texture array pixels match the direct texture.");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_AlphaBlendAndDepthTest(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        using (device.EnterContextScope())
        {
            const int size = 32;
            var colorTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var depthTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource));

            var opaqueDepthPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Less,
                    ZWrite = true,
                    Blend = false
                },
                VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                VertexStride: 12,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosOnlyVertexShader()),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildUboColorFragmentShader())));

            var alphaBlendPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.LEqual,
                    ZWrite = false,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.Zero
                },
                VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                VertexStride: 12,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosOnlyVertexShader()),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildUboColorFragmentShader())));

            uint[] indices = [0, 1, 2, 0, 2, 3];
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);
            var ubo = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);

            device.ClearColor(colorTarget, new NumericsVector4(0, 0, 0, 1));
            device.ClearDepth(depthTarget, 1.0f);

            // 1) Far quad at z = 0.7 (red)
            var vbFar = CreateFullscreenQuadZ(device, 0.7f);
            device.UpdateBuffer<NumericsVector4>(ubo, [new NumericsVector4(1, 0, 0, 1)]);
            device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, depthTarget, opaqueDepthPipe, 0, 0, size, size));
            device.SetGeometry(vbFar, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ubo);
            device.DrawIndexed(6);

            // 2) Near quad at z = 0.3 (green) -> passes depth test and overwrites red
            var vbNear = CreateFullscreenQuadZ(device, 0.3f);
            device.UpdateBuffer<NumericsVector4>(ubo, [new NumericsVector4(0, 1, 0, 1)]);
            device.SetGeometry(vbNear, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            // 3) Farther quad at z = 0.9 (blue) -> MUST be rejected by depth test!
            var vbBack = CreateFullscreenQuadZ(device, 0.9f);
            device.UpdateBuffer<NumericsVector4>(ubo, [new NumericsVector4(0, 0, 1, 1)]);
            device.SetGeometry(vbBack, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] afterDepth = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(afterDepth, size, 16, 16, 0, 255, 0, 255, tolerance: 2);

            byte[] depthBytes = device.ReadPixels(depthTarget, size, size, PreviewTextureFormat.Depth32Float);
            float centerDepth = MemoryMarshal.Cast<byte, float>(depthBytes)[16 * size + 16];
            Assert.InRange(centerDepth, 0.29f, 0.31f);

            // 4) Blended quad at z = 0.1 (blue @ 50% alpha) -> RGB blends with green to (0, ~128, ~128),
            //    and separate alpha blend (One, Zero) writes srcA = 0.5 (~128).
            var vbFront = CreateFullscreenQuadZ(device, 0.1f);
            device.UpdateBuffer<NumericsVector4>(ubo, [new NumericsVector4(0, 0, 1, 0.5f)]);
            device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, depthTarget, alphaBlendPipe, 0, 0, size, size));
            device.SetGeometry(vbFront, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ubo);
            device.DrawIndexed(6);

            byte[] afterBlend = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(afterBlend, size, 16, 16, 0, 128, 128, 128, tolerance: 4);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_GrabPassCheckerboardClear(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        using (device.EnterContextScope())
        {
            const int size = 64;
            var colorTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var depthTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource));

            device.ClearFrame(colorTarget, depthTarget, size, showBackgroundPattern: true, background: 0.18f, depthValue: 1.0f);
            byte[] pixels = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);

            // Tile (row=0, col=0) is light checkerboard tile: (0.32, 0.35, 0.40, 1.0) -> (~82, ~89, ~102, 255)
            AssertPixelApprox(pixels, size, 4, 4, 82, 89, 102, 255, tolerance: 2);
            // Tile (row=0, col=1) is background color: (0.18, 0.18, 0.18, 1.0) -> (~46, ~46, ~46, 255)
            AssertPixelApprox(pixels, size, 12, 4, 46, 46, 46, 255, tolerance: 2);
            // Tile (row=1, col=0) is background color
            AssertPixelApprox(pixels, size, 4, 12, 46, 46, 46, 255, tolerance: 2);
            // Tile (row=1, col=1) is light checkerboard tile
            AssertPixelApprox(pixels, size, 12, 12, 82, 89, 102, 255, tolerance: 2);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_MrtTwoTargetRenderPass(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        using (device.EnterContextScope())
        {
            const int size = 32;
            var rt0 = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var rt1 = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                VertexStride: 12,
                HasSecondaryColorTarget: true,
                ColorTargetCount: 2,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosOnlyVertexShader()),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildMrtTwoTargetFragmentShader())));

            var vb = CreateFullscreenQuadZ(device, 0.5f);
            uint[] indices = [0, 1, 2, 0, 2, 3];
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);

            device.ClearColor(rt0, new NumericsVector4(0, 0, 0, 1));
            device.ClearColor(rt1, new NumericsVector4(0, 0, 0, 1));
            device.SetRenderPass(new PreviewRenderPassDesc(rt0, default, pipeline, 0, 0, size, size, SecondaryColorTarget: rt1));
            device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] p0 = device.ReadPixels(rt0, size, size, PreviewTextureFormat.Rgba8Unorm);
            byte[] p1 = device.ReadPixels(rt1, size, size, PreviewTextureFormat.Rgba8Unorm);

            // RT0 = (1.0, 0.2, 0.0, 1.0) -> (255, 51, 0, 255)
            AssertPixelApprox(p0, size, 16, 16, 255, 51, 0, 255, tolerance: 3);
            // RT1 = (0.0, 0.8, 1.0, 1.0) -> (0, 204, 255, 255)
            AssertPixelApprox(p1, size, 16, 16, 0, 204, 255, 255, tolerance: 3);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_Msaa4xRenderAndResolve(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        device.RequireMultisampling(PreviewTextureFormat.Rgba8Unorm, 4);

        using (device.EnterContextScope())
        {
            const int size = 64;
            var msaaColor = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource,
                SampleCount: 4));
            var resolved = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource));

            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: DummyStage(),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                VertexStride: 12,
                Multisampled: true,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosOnlyVertexShader()),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildUboColorFragmentShader())));

            // Diagonal triangle covering lower-left half
            float[] tri =
            [
                -1f,  1f, 0.5f,
                 1f,  1f, 0.5f,
                -1f, -1f, 0.5f
            ];
            uint[] indices = [0, 1, 2];
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(tri.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);
            var ubo = device.CreateBuffer(MemoryMarshal.AsBytes(new[] { new NumericsVector4(1, 0.5f, 0, 1) }.AsSpan()), PreviewBufferKind.Constant);

            device.ClearColor(msaaColor, new NumericsVector4(0, 0, 1, 1));
            device.SetRenderPass(new PreviewRenderPassDesc(msaaColor, default, pipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ubo);
            device.DrawIndexed(3);

            device.CopyColor(msaaColor, resolved, resolveMultisample: true);
            byte[] pixels = device.ReadPixels(resolved, size, size, PreviewTextureFormat.Rgba8Unorm);

            // Lower-left inside triangle -> orange (255, 128, 0, 255)
            AssertPixelApprox(pixels, size, 12, 52, 255, 128, 0, 255, tolerance: 3);
            // Upper-right outside triangle -> clear blue (0, 0, 255, 255)
            AssertPixelApprox(pixels, size, 52, 12, 0, 0, 255, 255, tolerance: 3);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_NativeComputeDispatch_RwTexture2DAndSsbo(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        Assert.True(device.Capabilities.SupportsCompute);

        using (device.EnterContextScope())
        {
            const int width = 16;
            const int height = 16;

            var rwTex = device.CreateTexture(new PreviewTextureDesc(
                width, height, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            var ssbo = device.CreateComputeBuffer(width * height, sizeof(uint));

            byte[] computeSpirV = SpirVTestShaders.BuildComputeRwImageAndSsboShader();
            var kernel = new ShaderPreviewComputeKernel(
                "VulkanComputeTest", "CSMain", DummyStage(), 4, 4, 1,
                [
                    new ShaderPreviewComputeOutput("OutTex", 0, ShaderPreviewTextureDimension.Texture2D),
                    new ShaderPreviewComputeOutput("OutBuf", 1, null)
                ]);
            var computePipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                kernel,
                NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, computeSpirV)));

            device.ClearComputeOutput(rwTex);
            device.ClearComputeOutput(ssbo);
            device.BindComputePipeline(computePipe);
            device.SetComputeOutput(0, rwTex);
            device.SetComputeOutput(1, ssbo);
            device.Dispatch(width / 4u, height / 4u, 1u);

            if (device.Capabilities.SupportsAsyncCompute)
            {
                device.DispatchAsync(width / 4u, height / 4u, 1u);
                device.WaitForCompute();
                _output.WriteLine("Dispatched on the second GPU queue.");
            }
            else Assert.Throws<NotSupportedException>(() => device.DispatchAsync(1, 1, 1));

            // Verify RWTexture2D output via ReadPixels
            byte[] pixels = device.ReadPixels(rwTex, width, height, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(pixels, width, 0, 0, 0, 0, 128, 255, tolerance: 2);
            AssertPixelApprox(pixels, width, 15, 0, 255, 0, 128, 255, tolerance: 2);
            AssertPixelApprox(pixels, width, 0, 15, 0, 255, 128, 255, tolerance: 2);
            AssertPixelApprox(pixels, width, 15, 15, 255, 255, 128, 255, tolerance: 2);

            // Verify SSBO output via ReadComputeBuffer
            byte[] ssboBytes = device.ReadComputeBuffer(ssbo);
            var ssboUints = MemoryMarshal.Cast<byte, uint>(ssboBytes);
            Assert.Equal(width * height, ssboUints.Length);
            for (uint y = 0; y < height; y++)
            {
                for (uint x = 0; x < width; x++)
                {
                    uint expected = y * 1000u + x + 1u;
                    Assert.Equal(expected, ssboUints[(int)(y * width + x)]);
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_AllTextureFormatsDimensionsAndCopies(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        using (device.EnterContextScope())
        {
            foreach (PreviewTextureFormat fmt in Enum.GetValues<PreviewTextureFormat>())
            {
                bool isDepth = PreviewTextureFormatInfo.IsDepthFormat(fmt);
                var usage = isDepth
                    ? PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource
                    : PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination;

                int w = 4;
                int h = 4;
                int bytes = PreviewTextureFormatInfo.IsBlockCompressed(fmt)
                    ? PreviewTextureFormatInfo.GetBytesPerBlock(fmt)
                    : w * h * PreviewTextureFormatInfo.GetBytesPerBlock(fmt);

                byte[] data = new byte[bytes];
                for (int i = 0; i < data.Length; i++) data[i] = (byte)((i * 17 + 31) & 0xFF);

                var handle = device.CreateTexture(new PreviewTextureDesc(w, h, fmt, usage), isDepth ? default : data);
                Assert.True(handle.IsValid);
            }

            // Dimensions: Texture2DArray, Cube, Texture3D
            var arrTex = device.CreateTexture(
                new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, ArraySize: 2),
                new byte[4 * 4 * 4 * 2],
                [
                    new PreviewTextureSubresource(0, 64, 16, 64),
                    new PreviewTextureSubresource(64, 64, 16, 64)
                ]);
            var cubeTex = device.CreateTexture(
                new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Cube, ArraySize: 6),
                new byte[4 * 4 * 4 * 6],
                [
                    new PreviewTextureSubresource(0, 64, 16, 64),
                    new PreviewTextureSubresource(64, 64, 16, 64),
                    new PreviewTextureSubresource(128, 64, 16, 64),
                    new PreviewTextureSubresource(192, 64, 16, 64),
                    new PreviewTextureSubresource(256, 64, 16, 64),
                    new PreviewTextureSubresource(320, 64, 16, 64)
                ]);
            var volTex = device.CreateTexture(
                new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Texture3D, Depth: 2),
                new byte[4 * 4 * 4 * 2]);
            // Mipped Texture3D must keep VK_IMAGE_VIEW_TYPE_3D for its single-mip attachment/storage view
            int mip0Bytes = 4 * 4 * 4 * 4;
            int mip1Bytes = 2 * 2 * 2 * 4;
            var mippedVolTex = device.CreateTexture(
                new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
                    Dimension: ShaderPreviewTextureDimension.Texture3D, MipLevels: 2, Depth: 4),
                new byte[mip0Bytes + mip1Bytes],
                [
                    new PreviewTextureSubresource(0, mip0Bytes, 16, 64),
                    new PreviewTextureSubresource(mip0Bytes, mip1Bytes, 8, 16)
                ]);
            Assert.True(arrTex.IsValid && cubeTex.IsValid && volTex.IsValid && mippedVolTex.IsValid);

            // B4G4R4A4Unorm channel-order check (DXGI A4R4G4B4: bits 15..12=A, 11..8=R, 7..4=G, 3..0=B)
            // Pixel 0xFA52 => A=0xF(255), R=0xA(170), G=0x5(85), B=0x2(34)
            ushort[] b4g4r4a4 = [0xFA52, 0xFA52, 0xFA52, 0xFA52];
            var b4Tex = device.CreateTexture(
                new PreviewTextureDesc(2, 2, PreviewTextureFormat.B4G4R4A4Unorm,
                    PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource),
                MemoryMarshal.AsBytes(b4g4r4a4.AsSpan()));
            byte[] b4Pixels = device.ReadPixels(b4Tex, 2, 2, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(b4Pixels, 2, 0, 0, 170, 85, 34, 255, tolerance: 1);

            // MirrorClampToEdge sampler (WrapMode = 3) must succeed cleanly whether or not extension is advertised
            var mirrorClampSampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 3));
            Assert.True(mirrorClampSampler.IsValid);

            // UpdateTexture2D + CopySubresource verification
            byte[] magenta = new byte[4 * 4 * 4];
            for (int i = 0; i < 16; i++)
            {
                magenta[i * 4 + 0] = 240;
                magenta[i * 4 + 1] = 20;
                magenta[i * 4 + 2] = 220;
                magenta[i * 4 + 3] = 255;
            }
            device.UpdateTexture2D(arrTex, magenta, rowPitch: 16, arraySlice: 1, mipLevel: 0);

            var dst2D = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource));
            device.CopySubresource(arrTex, 0, 1, dst2D, 0, 0);

            byte[] read = device.ReadPixels(dst2D, 4, 4, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(read, 4, 2, 2, 240, 20, 220, 255, tolerance: 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_DepthOnlyPassAndMsaaCrossFormatResolve(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var device = new VulkanPreviewDevice(forceSoftware);
        using (device.EnterContextScope())
        {
            const int size = 32;
            var depthTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource));

            // Depth-only pipeline with NO fragment shader stage
            var depthOnlyPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: DummyStage(),
                Fragment: null,
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Less, ZWrite = true },
                VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                VertexStride: 12,
                DepthOnly: true,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosOnlyVertexShader())));

            var vb = CreateFullscreenQuadZ(device, 0.25f);
            uint[] indices = [0, 1, 2, 0, 2, 3];
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);

            device.ClearDepth(depthTarget, 1.0f);
            device.SetRenderPass(new PreviewRenderPassDesc(default, depthTarget, depthOnlyPipe, 0, 0, size, size));
            device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] depthBytes = device.ReadPixels(depthTarget, size, size, PreviewTextureFormat.Depth32Float);
            float sampledDepth = MemoryMarshal.Cast<byte, float>(depthBytes)[16 * size + 16];
            Assert.InRange(sampledDepth, 0.24f, 0.26f);

            // MSAA 4x Rgba16Float -> 1x Rgba8Unorm cross-format resolve + ReadPixels
            var msaaHdr = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba16Float,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource,
                SampleCount: 4));
            var resolvedLdr = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource));

            device.ClearColor(msaaHdr, new NumericsVector4(0.25f, 0.75f, 0.5f, 1.0f));
            device.CopyColor(msaaHdr, resolvedLdr, resolveMultisample: true);

            byte[] ldrPixels = device.ReadPixels(resolvedLdr, size, size, PreviewTextureFormat.Rgba8Unorm);
            AssertPixelApprox(ldrPixels, size, 16, 16, 64, 191, 128, 255, tolerance: 3);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_BufferGrowthRejectsNonSpirVAndDisposesIdempotently(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        var device = new VulkanPreviewDevice(forceSoftware);
        try
        {
            using (device.EnterContextScope())
            {
                // Buffer growth via UpdateBuffer larger than initial size
                var ubo = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
                byte[] grown = new byte[256];
                for (int i = 0; i < grown.Length; i++) grown[i] = (byte)i;
                device.UpdateBuffer(ubo, grown);

                // Non-SPIR-V (e.g. DXBC) stage must fail cleanly with NotSupportedException
                byte[] fakeDxbc = [0x44, 0x58, 0x42, 0x43, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
                Assert.Throws<NotSupportedException>(() => device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: new ShaderPreviewStage(fakeDxbc, [], []),
                    Fragment: new ShaderPreviewStage(fakeDxbc, [], []),
                    State: new ShaderPreviewState(),
                    VertexAttributes: [],
                    VertexStride: 0)));

                Assert.Throws<InvalidDataException>(() => device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: DummyStage(), Fragment: DummyStage(), State: new ShaderPreviewState(),
                    VertexAttributes: [], VertexStride: 0,
                    NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildUboColorFragmentShader()))));
                Assert.Throws<InvalidDataException>(() => device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: DummyStage(), Fragment: DummyStage(), State: new ShaderPreviewState(),
                    VertexAttributes: [], VertexStride: 0,
                    NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosOnlyVertexShader(), "missing"))));

                // Corrupt SPIR-V declaring out-of-range DescriptorSet (> 32) must fail cleanly with InvalidDataException
                byte[] badSetFs = SpirVTestShaders.BuildUboColorFragmentShader(descriptorSet: 99u);
                Assert.Throws<InvalidDataException>(() => device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: DummyStage(),
                    Fragment: DummyStage(),
                    State: new ShaderPreviewState(),
                    VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                    VertexStride: 12,
                    NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, SpirVTestShaders.BuildPosOnlyVertexShader()),
                    NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, badSetFs))));

                device.ClearBindings();
            }
        }
        finally
        {
            device.Dispose();
            device.Dispose(); // Must be idempotent
        }
    }

    // -------------------------------------------------------------------------
    // Real Unity Android 6000.5 SMOL-V -> SPIR-V Zero-Conversion Execution
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanPreviewDevice_RealUnity6000_5_AndroidSpirV_ExecutesWithZeroConversion(bool forceSoftware)
    {
        if (!TryEnsureVulkanAvailable(forceSoftware))
        {
            return;
        }

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/Android/lz4/fixture"));

        var shaders = manager.ProjectIndex.GetHandles()
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.Equal(2, shaders.Length);

        Shader unlitShader = shaders.Single(s => s.m_ParsedForm?.m_Name == "Fixture/Unlit");
        Shader standardShader = shaders.Single(s => s.m_ParsedForm?.m_Name == "Standard");

        Assert.Equal(ShaderCompilerPlatform.Vulkan,
            MultiIrShaderExtractor.SelectBestPlatformForBackend(unlitShader, TargetGraphicsBackend.Vulkan));
        var unlitPrograms = MultiIrShaderExtractor.ExtractForBackend(unlitShader, TargetGraphicsBackend.Vulkan);
        Assert.NotEmpty(unlitPrograms);
        var unlit = unlitPrograms[0];
        Assert.NotNull(unlit.Vertex);
        Assert.NotNull(unlit.Fragment);
        Assert.Equal(ShaderIrFormat.SpirV, unlit.Vertex!.Format);
        Assert.Equal(ShaderIrFormat.SpirV, unlit.Fragment!.Format);
        Assert.True(MultiIrShaderExtractor.IsZeroConversionMatch(TargetGraphicsBackend.Vulkan, unlit.Vertex.Format));
        Assert.True(MultiIrShaderExtractor.IsZeroConversionMatch(TargetGraphicsBackend.Vulkan, unlit.Fragment.Format));

        var standardPrograms = MultiIrShaderExtractor.ExtractForBackend(standardShader, TargetGraphicsBackend.Vulkan);
        Assert.NotEmpty(standardPrograms);

        using var device = new VulkanPreviewDevice(forceSoftware);
        using (device.EnterContextScope())
        {
            const int size = 64;
            var colorTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var depthTarget = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource));

            // 1) Feed REAL Unity Android 6000.5 Fixture/Unlit SMOL-V -> SPIR-V directly to vkCreateShaderModule (zero translation!)
            PreviewVertexAttribute[] attrs =
            [
                new("POSITION", 0, 0, 3),
                new("NORMAL", 0, 12, 3),
                new("TANGENT", 0, 24, 4),
                new("COLOR", 0, 40, 4),
                new("TEXCOORD", 0, 56, 2)
            ];
            const int stride = 64;

            var unlitPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(unlit.Vertex.Payload, unlit.Vertex.Buffers, unlit.Vertex.Textures),
                Fragment: new ShaderPreviewStage(unlit.Fragment.Payload, unlit.Fragment.Buffers, unlit.Fragment.Textures),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
                VertexAttributes: attrs,
                VertexStride: stride,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, unlit.Vertex.Payload, unlit.Vertex.EntryPoint),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, unlit.Fragment.Payload, unlit.Fragment.EntryPoint)));

            // Centered quad covering [-0.6, 0.6] in clip space (with identity MVP)
            float[] quadVerts =
            [
                // pos(3), norm(3), tan(4), col(4), uv(2)
                -0.6f, -0.6f, 0.5f,  0f, 0f, -1f,  1f, 0f, 0f, 1f,  1f, 1f, 1f, 1f,  0f, 0f,
                 0.6f, -0.6f, 0.5f,  0f, 0f, -1f,  1f, 0f, 0f, 1f,  1f, 1f, 1f, 1f,  1f, 0f,
                 0.6f,  0.6f, 0.5f,  0f, 0f, -1f,  1f, 0f, 0f, 1f,  1f, 1f, 1f, 1f,  1f, 1f,
                -0.6f,  0.6f, 0.5f,  0f, 0f, -1f,  1f, 0f, 0f, 1f,  1f, 1f, 1f, 1f,  0f, 1f
            ];
            uint[] indices = [0, 1, 2, 0, 2, 3];
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(quadVerts.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);

            // White 2x2 texture for _MainTex so output color directly reflects _Tint * _Strength
            byte[] whiteTex = [255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255];
            var mainTex = device.CreateTexture(
                new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                whiteTex);
            var sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));

            // Pack reflected VGlobals (unity_ObjectToWorld, unity_MatrixVP, _MainTex_ST)
            var vsCbufHandles = new List<(int PackedSlot, GpuBufferHandle Handle)>();
            foreach (var cb in unlit.Vertex.Buffers)
            {
                if (cb.Slot < 0 || cb.Size <= 0) continue;
                byte[] data = PackReflectedUniformBuffer(cb, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
                {
                    ["_MainTex_ST"] = new(1f, 1f, 0f, 0f)
                });
                var handle = device.CreateBuffer(data, PreviewBufferKind.Constant, mutable: true);
                vsCbufHandles.Add((VulkanPreviewDevice.PackDescriptorSlot(cb.DescriptorSet, cb.Slot), handle));
            }

            // Pack reflected PGlobals (_Tint = warm orange, _Strength = 1.0)
            var fsCbufHandles = new List<(int PackedSlot, ShaderPreviewBuffer Layout, GpuBufferHandle Handle)>();
            foreach (var cb in unlit.Fragment.Buffers)
            {
                if (cb.Slot < 0 || cb.Size <= 0) continue;
                byte[] data = PackReflectedUniformBuffer(cb, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
                {
                    ["_Tint"] = new(0.9f, 0.4f, 0.2f, 1.0f),
                    ["_Strength"] = new(1.0f, 0f, 0f, 0f)
                });
                var handle = device.CreateBuffer(data, PreviewBufferKind.Constant, mutable: true);
                fsCbufHandles.Add((VulkanPreviewDevice.PackDescriptorSlot(cb.DescriptorSet, cb.Slot), cb, handle));
            }

            device.ClearColor(colorTarget, new NumericsVector4(0f, 0f, 1f, 1f));
            device.ClearDepth(depthTarget, 1f);
            device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, depthTarget, unlitPipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, stride, PreviewPrimitiveTopology.TriangleList);
            foreach (var (slot, handle) in vsCbufHandles)
            {
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, slot, handle);
            }
            foreach (var (slot, _, handle) in fsCbufHandles)
            {
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, slot, handle);
            }
            foreach (var texBind in unlit.Fragment.Textures)
            {
                int packedSlot = VulkanPreviewDevice.PackDescriptorSlot(texBind.DescriptorSet, texBind.Slot);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, packedSlot, mainTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, packedSlot, sampler);
            }
            device.DrawIndexed(6);

            byte[] warmPixels = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            // Corner (2, 2) outside quad must remain clear blue (0, 0, 255, 255)
            AssertPixelApprox(warmPixels, size, 2, 2, 0, 0, 255, 255, tolerance: 2);
            // Center (32, 32) inside quad must reflect warm orange tint (~230, ~102, ~51)
            int center = (32 * size + 32) * 4;
            _output.WriteLine($"Real Android 6000.5 Fixture/Unlit SPIR-V (forceSoftware={forceSoftware}) warm center RGBA=({warmPixels[center]}, {warmPixels[center + 1]}, {warmPixels[center + 2]}, {warmPixels[center + 3]})");
            Assert.True(warmPixels[center] > 180, $"Expected strong red channel from _Tint, got {warmPixels[center]}.");
            Assert.True(warmPixels[center + 1] > 70 && warmPixels[center + 1] < 150, $"Expected mid green channel, got {warmPixels[center + 1]}.");
            Assert.True(warmPixels[center + 2] < 90, $"Expected low blue channel, got {warmPixels[center + 2]}.");

            // Update PGlobals _Tint to cool cyan (0.1, 0.85, 0.95, 1.0) and verify deterministic shader response
            foreach (var (_, layout, handle) in fsCbufHandles)
            {
                byte[] updated = PackReflectedUniformBuffer(layout, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
                {
                    ["_Tint"] = new(0.1f, 0.85f, 0.95f, 1.0f),
                    ["_Strength"] = new(1.0f, 0f, 0f, 0f)
                });
                device.UpdateBuffer(handle, updated);
            }
            device.ClearColor(colorTarget, new NumericsVector4(0f, 0f, 1f, 1f));
            device.ClearDepth(depthTarget, 1f);
            device.DrawIndexed(6);

            byte[] coolPixels = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            _output.WriteLine($"Real Android 6000.5 Fixture/Unlit SPIR-V (forceSoftware={forceSoftware}) cool center RGBA=({coolPixels[center]}, {coolPixels[center + 1]}, {coolPixels[center + 2]}, {coolPixels[center + 3]})");
            Assert.True(coolPixels[center] < 60, $"Expected low red channel from cool _Tint, got {coolPixels[center]}.");
            Assert.True(coolPixels[center + 1] > 180, $"Expected high green channel from cool _Tint, got {coolPixels[center + 1]}.");
            Assert.True(coolPixels[center + 2] > 200, $"Expected high blue channel from cool _Tint, got {coolPixels[center + 2]}.");

            // 2) Also verify real Unity Android 6000.5 Standard SPIR-V compiles directly via vkCreateShaderModule + CreateGraphicsPipeline and draws cleanly
            var stdBase = standardPrograms.First(p => p.Vertex != null && p.Fragment != null && p.LightMode.Equals("FORWARDBASE", StringComparison.OrdinalIgnoreCase));
            var stdPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(stdBase.Vertex!.Payload, stdBase.Vertex.Buffers, stdBase.Vertex.Textures),
                Fragment: new ShaderPreviewStage(stdBase.Fragment!.Payload, stdBase.Fragment.Buffers, stdBase.Fragment.Textures),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual },
                VertexAttributes: attrs,
                VertexStride: stride,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, stdBase.Vertex.Payload, stdBase.Vertex.EntryPoint),
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, stdBase.Fragment.Payload, stdBase.Fragment.EntryPoint)));

            device.ClearBindings();
            foreach (var cb in stdBase.Vertex.Buffers)
            {
                if (cb.Slot < 0 || cb.Size <= 0) continue;
                byte[] data = PackReflectedUniformBuffer(cb, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
                {
                    ["_MainTex_ST"] = new(1f, 1f, 0f, 0f)
                });
                var h = device.CreateBuffer(data, PreviewBufferKind.Constant);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, VulkanPreviewDevice.PackDescriptorSlot(cb.DescriptorSet, cb.Slot), h);
            }
            foreach (var cb in stdBase.Fragment.Buffers)
            {
                if (cb.Slot < 0 || cb.Size <= 0) continue;
                byte[] data = PackReflectedUniformBuffer(cb, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
                {
                    ["_Color"] = new(0.8f, 0.7f, 0.6f, 1.0f),
                    ["_LightColor0"] = new(1.0f, 1.0f, 1.0f, 1.0f),
                    ["_WorldSpaceLightPos0"] = new(0.0f, 0.0f, -1.0f, 0.0f),
                    ["unity_SHAr"] = new(0f, 0f, 0f, 0.3f),
                    ["unity_SHAg"] = new(0f, 0f, 0f, 0.3f),
                    ["unity_SHAb"] = new(0f, 0f, 0f, 0.3f)
                });
                var h = device.CreateBuffer(data, PreviewBufferKind.Constant);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VulkanPreviewDevice.PackDescriptorSlot(cb.DescriptorSet, cb.Slot), h);
            }

            device.ClearColor(colorTarget, new NumericsVector4(0f, 0f, 0f, 0f));
            device.ClearDepth(depthTarget, 1f);
            device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, depthTarget, stdPipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, stride, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] stdPixels = device.ReadPixels(colorTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(0, stdPixels[0]);
            Assert.Equal(0, stdPixels[3]);
            Assert.Equal(255, stdPixels[center + 3]);
            _output.WriteLine($"Real Android 6000.5 Standard FORWARDBASE SPIR-V (forceSoftware={forceSoftware}) center RGBA=({stdPixels[center]}, {stdPixels[center + 1]}, {stdPixels[center + 2]}, {stdPixels[center + 3]})");
        }
    }

    private static byte[] PackReflectedUniformBuffer(ShaderPreviewBuffer layout, IReadOnlyDictionary<string, NumericsVector4> values)
    {
        var data = new byte[Math.Max(16, layout.Size)];
        var identity = System.Numerics.Matrix4x4.Identity;

        foreach (var param in layout.Parameters)
        {
            if (param.Offset < 0 || param.Offset >= data.Length)
            {
                continue;
            }

            if (param.IsMatrix)
            {
                int floats = Math.Min(16, Math.Max(4, param.Rows * param.Columns));
                int bytes = floats * sizeof(float);
                if (param.Offset + bytes <= data.Length)
                {
                    ReadOnlySpan<byte> matBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref identity, 1));
                    matBytes.Slice(0, bytes).CopyTo(data.AsSpan(param.Offset, bytes));
                }
            }
            else if (values.TryGetValue(param.Name, out var vec))
            {
                int count = Math.Clamp(param.Columns, 1, 4);
                int bytes = count * sizeof(float);
                if (param.Offset + bytes <= data.Length)
                {
                    ReadOnlySpan<byte> vecBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref vec, 1));
                    vecBytes.Slice(0, bytes).CopyTo(data.AsSpan(param.Offset, bytes));
                }
            }
        }

        return data;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static ShaderPreviewStage DummyStage() => new([], [], []);

    private static GpuBufferHandle CreateFullscreenQuadZ(VulkanPreviewDevice device, float z)
    {
        float[] verts =
        [
            -1f, -1f, z,
             1f, -1f, z,
             1f,  1f, z,
            -1f,  1f, z
        ];
        return device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
    }

    private static void AssertPixelApprox(byte[] pixels, int width, int x, int y, byte r, byte g, byte b, byte a, int tolerance)
    {
        int idx = (y * width + x) * 4;
        Assert.InRange(Math.Abs(pixels[idx + 0] - r), 0, tolerance);
        Assert.InRange(Math.Abs(pixels[idx + 1] - g), 0, tolerance);
        Assert.InRange(Math.Abs(pixels[idx + 2] - b), 0, tolerance);
        Assert.InRange(Math.Abs(pixels[idx + 3] - a), 0, tolerance);
    }

    // -------------------------------------------------------------------------
    // Pure-C# SPIR-V 1.0 Binary Shader Builder (Zero External Compiler Needed)
    // -------------------------------------------------------------------------

    private sealed class SpirVBuilder
    {
        private uint _nextId = 1;
        private readonly List<uint> _capabilities = new();
        private readonly List<uint> _memoryModel = new();
        private readonly List<uint> _entryPoints = new();
        private readonly List<uint> _executionModes = new();
        private readonly List<uint> _debug = new();
        private readonly List<uint> _annotations = new();
        private readonly List<uint> _types = new();
        private readonly List<uint> _functions = new();

        public uint AllocId() => _nextId++;

        private static void Emit(List<uint> target, uint opcode, params uint[] operands)
        {
            uint wordCount = (uint)(1 + operands.Length);
            target.Add((wordCount << 16) | opcode);
            foreach (uint op in operands) target.Add(op);
        }

        private static uint[] EncodeString(string s)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            int words = (utf8.Length + 4) / 4; // includes null terminator
            uint[] res = new uint[words];
            Span<byte> bytes = MemoryMarshal.AsBytes(res.AsSpan());
            utf8.CopyTo(bytes);
            return res;
        }

        public void Extension(string name) => Emit(_capabilities, 10, EncodeString(name));
        public void Capability(uint cap) => Emit(_capabilities, 17, cap);
        public void MemoryModel(uint addressing, uint memory) => Emit(_memoryModel, 14, addressing, memory);

        public void EntryPoint(uint execModel, uint funcId, string name, params uint[] interfaces)
        {
            uint[] nameWords = EncodeString(name);
            var ops = new List<uint>(2 + nameWords.Length + interfaces.Length) { execModel, funcId };
            ops.AddRange(nameWords);
            ops.AddRange(interfaces);
            Emit(_entryPoints, 15, ops.ToArray());
        }

        public void ExecutionMode(uint funcId, uint mode, params uint[] literals)
        {
            var ops = new List<uint>(2 + literals.Length) { funcId, mode };
            ops.AddRange(literals);
            Emit(_executionModes, 16, ops.ToArray());
        }

        public void Name(uint target, string name)
        {
            uint[] nameWords = EncodeString(name);
            var ops = new List<uint>(1 + nameWords.Length) { target };
            ops.AddRange(nameWords);
            Emit(_debug, 5, ops.ToArray());
        }

        public void Decorate(uint target, uint decoration, params uint[] literals)
        {
            var ops = new List<uint>(2 + literals.Length) { target, decoration };
            ops.AddRange(literals);
            Emit(_annotations, 71, ops.ToArray());
        }

        public void MemberDecorate(uint structType, uint member, uint decoration, params uint[] literals)
        {
            var ops = new List<uint>(3 + literals.Length) { structType, member, decoration };
            ops.AddRange(literals);
            Emit(_annotations, 72, ops.ToArray());
        }

        public uint TypeVoid() { uint id = AllocId(); Emit(_types, 19, id); return id; }
        public uint TypeFunction(uint retType) { uint id = AllocId(); Emit(_types, 33, id, retType); return id; }
        public uint TypeInt(uint width, uint signedness) { uint id = AllocId(); Emit(_types, 21, id, width, signedness); return id; }
        public uint TypeFloat(uint width) { uint id = AllocId(); Emit(_types, 22, id, width); return id; }
        public uint TypeVector(uint compType, uint count) { uint id = AllocId(); Emit(_types, 23, id, compType, count); return id; }
        public uint TypeImage(uint sampledType, uint dim, uint depth, uint arrayed, uint ms, uint sampled, uint format)
        {
            uint id = AllocId();
            Emit(_types, 25, id, sampledType, dim, depth, arrayed, ms, sampled, format);
            return id;
        }
        public uint TypeSampler() { uint id = AllocId(); Emit(_types, 26, id); return id; }
        public uint TypeSampledImage(uint imageType) { uint id = AllocId(); Emit(_types, 27, id, imageType); return id; }
        public uint TypeRuntimeArray(uint elemType) { uint id = AllocId(); Emit(_types, 29, id, elemType); return id; }
        public uint TypeStruct(params uint[] members)
        {
            uint id = AllocId();
            var ops = new uint[1 + members.Length];
            ops[0] = id;
            members.CopyTo(ops, 1);
            Emit(_types, 30, ops);
            return id;
        }
        public uint TypePointer(uint storageClass, uint pointeeType) { uint id = AllocId(); Emit(_types, 32, id, storageClass, pointeeType); return id; }
        public uint ConstantU32(uint typeId, uint value) { uint id = AllocId(); Emit(_types, 43, typeId, id, value); return id; }
        public uint ConstantS32(uint typeId, int value) { uint id = AllocId(); Emit(_types, 43, typeId, id, unchecked((uint)value)); return id; }
        public uint ConstantF32(uint typeId, float value) { uint id = AllocId(); Emit(_types, 43, typeId, id, BitConverter.SingleToUInt32Bits(value)); return id; }
        public uint ConstantComposite(uint typeId, params uint[] constituents)
        {
            uint id = AllocId();
            var ops = new uint[2 + constituents.Length];
            ops[0] = typeId;
            ops[1] = id;
            constituents.CopyTo(ops, 2);
            Emit(_types, 44, ops);
            return id;
        }
        public uint Variable(uint ptrType, uint storageClass) { uint id = AllocId(); Emit(_types, 59, ptrType, id, storageClass); return id; }

        public uint Function(uint retType, uint funcType) { uint id = AllocId(); Emit(_functions, 54, retType, id, 0, funcType); return id; }
        public uint Label() { uint id = AllocId(); Emit(_functions, 248, id); return id; }
        public uint Load(uint resType, uint ptr) { uint id = AllocId(); Emit(_functions, 61, resType, id, ptr); return id; }
        public void Store(uint ptr, uint obj) => Emit(_functions, 62, ptr, obj);
        public uint AccessChain(uint resType, uint basePtr, params uint[] indices)
        {
            uint id = AllocId();
            var ops = new uint[3 + indices.Length];
            ops[0] = resType;
            ops[1] = id;
            ops[2] = basePtr;
            indices.CopyTo(ops, 3);
            Emit(_functions, 65, ops);
            return id;
        }
        public uint CompositeConstruct(uint resType, params uint[] constituents)
        {
            uint id = AllocId();
            var ops = new uint[2 + constituents.Length];
            ops[0] = resType;
            ops[1] = id;
            constituents.CopyTo(ops, 2);
            Emit(_functions, 80, ops);
            return id;
        }
        public uint CompositeExtract(uint resType, uint composite, uint index)
        {
            uint id = AllocId();
            Emit(_functions, 81, resType, id, composite, index);
            return id;
        }
        public uint SampledImage(uint resType, uint img, uint sampler)
        {
            uint id = AllocId();
            Emit(_functions, 86, resType, id, img, sampler);
            return id;
        }
        public uint ImageSampleImplicitLod(uint resType, uint sampledImage, uint coord)
        {
            uint id = AllocId();
            Emit(_functions, 87, resType, id, sampledImage, coord);
            return id;
        }
        public void ImageWrite(uint image, uint coord, uint texel) => Emit(_functions, 99, image, coord, texel);
        public uint ConvertUToF(uint resType, uint val) { uint id = AllocId(); Emit(_functions, 112, resType, id, val); return id; }
        public uint IAdd(uint resType, uint a, uint b) { uint id = AllocId(); Emit(_functions, 128, resType, id, a, b); return id; }
        public uint IMul(uint resType, uint a, uint b) { uint id = AllocId(); Emit(_functions, 132, resType, id, a, b); return id; }
        public uint FMul(uint resType, uint a, uint b) { uint id = AllocId(); Emit(_functions, 133, resType, id, a, b); return id; }
        public uint FDiv(uint resType, uint a, uint b) { uint id = AllocId(); Emit(_functions, 136, resType, id, a, b); return id; }
        public void Return() => Emit(_functions, 253);
        public void FunctionEnd() => Emit(_functions, 56);

        public byte[] Build()
        {
            var words = new List<uint>(64)
            {
                0x07230203u,
                0x00010000u,
                0u,
                _nextId,
                0u
            };
            words.AddRange(_capabilities);
            words.AddRange(_memoryModel);
            words.AddRange(_entryPoints);
            words.AddRange(_executionModes);
            words.AddRange(_debug);
            words.AddRange(_annotations);
            words.AddRange(_types);
            words.AddRange(_functions);

            var bytes = new byte[words.Count * 4];
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words)).CopyTo(bytes);
            return bytes;
        }
    }

    private static class SpirVTestShaders
    {
        public static byte[] BuildPassThroughVertexShader() => BuildPosOnlyVertexShader();

        public static byte[] BuildPosOnlyVertexShader()
        {
            var b = new SpirVBuilder();
            b.Capability(1); // Shader
            b.MemoryModel(0, 1); // Logical, GLSL450

            uint tVoid = b.TypeVoid();
            uint tFn = b.TypeFunction(tVoid);
            uint tFloat = b.TypeFloat(32);
            uint tVec3 = b.TypeVector(tFloat, 3);
            uint tVec4 = b.TypeVector(tFloat, 4);
            uint tInt = b.TypeInt(32, 1);

            uint tPerVertex = b.TypeStruct(tVec4);
            b.Decorate(tPerVertex, 2); // Block
            b.MemberDecorate(tPerVertex, 0, 11, 0); // BuiltIn Position

            uint ptrOutStruct = b.TypePointer(3, tPerVertex);
            uint ptrOutVec4 = b.TypePointer(3, tVec4);
            uint ptrInVec3 = b.TypePointer(1, tVec3);

            uint outPerVertex = b.Variable(ptrOutStruct, 3);
            uint inPos = b.Variable(ptrInVec3, 1);
            b.Name(inPos, "in_POSITION0");
            b.Decorate(inPos, 30, 0); // Location 0

            uint c0 = b.ConstantS32(tInt, 0);
            uint c1f = b.ConstantF32(tFloat, 1.0f);

            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint pos = b.Load(tVec3, inPos);
            uint px = b.CompositeExtract(tFloat, pos, 0);
            uint py = b.CompositeExtract(tFloat, pos, 1);
            uint pz = b.CompositeExtract(tFloat, pos, 2);
            uint clip = b.CompositeConstruct(tVec4, px, py, pz, c1f);
            uint posPtr = b.AccessChain(ptrOutVec4, outPerVertex, c0);
            b.Store(posPtr, clip);
            b.Return();
            b.FunctionEnd();

            b.EntryPoint(0, main, "main", outPerVertex, inPos);
            return b.Build();
        }

        public static byte[] BuildPosUvVertexShader()
        {
            var b = new SpirVBuilder();
            b.Capability(1);
            b.MemoryModel(0, 1);

            uint tVoid = b.TypeVoid();
            uint tFn = b.TypeFunction(tVoid);
            uint tFloat = b.TypeFloat(32);
            uint tVec2 = b.TypeVector(tFloat, 2);
            uint tVec3 = b.TypeVector(tFloat, 3);
            uint tVec4 = b.TypeVector(tFloat, 4);
            uint tInt = b.TypeInt(32, 1);

            uint tPerVertex = b.TypeStruct(tVec4);
            b.Decorate(tPerVertex, 2);
            b.MemberDecorate(tPerVertex, 0, 11, 0);

            uint ptrOutStruct = b.TypePointer(3, tPerVertex);
            uint ptrOutVec4 = b.TypePointer(3, tVec4);
            uint ptrOutVec2 = b.TypePointer(3, tVec2);
            uint ptrInVec3 = b.TypePointer(1, tVec3);
            uint ptrInVec2 = b.TypePointer(1, tVec2);

            uint outPerVertex = b.Variable(ptrOutStruct, 3);
            uint outUv = b.Variable(ptrOutVec2, 3);
            uint inPos = b.Variable(ptrInVec3, 1);
            uint inUv = b.Variable(ptrInVec2, 1);

            b.Name(inPos, "in_POSITION0");
            b.Name(inUv, "in_TEXCOORD0");
            b.Decorate(inPos, 30, 0);
            b.Decorate(inUv, 30, 1);
            b.Decorate(outUv, 30, 0);

            uint c0 = b.ConstantS32(tInt, 0);
            uint c1f = b.ConstantF32(tFloat, 1.0f);

            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint pos = b.Load(tVec3, inPos);
            uint px = b.CompositeExtract(tFloat, pos, 0);
            uint py = b.CompositeExtract(tFloat, pos, 1);
            uint pz = b.CompositeExtract(tFloat, pos, 2);
            uint clip = b.CompositeConstruct(tVec4, px, py, pz, c1f);
            uint posPtr = b.AccessChain(ptrOutVec4, outPerVertex, c0);
            b.Store(posPtr, clip);
            uint uv = b.Load(tVec2, inUv);
            b.Store(outUv, uv);
            b.Return();
            b.FunctionEnd();

            b.EntryPoint(0, main, "main", outPerVertex, outUv, inPos, inUv);
            return b.Build();
        }

        public static byte[] BuildUboColorFragmentShader(uint descriptorSet = 0u)
        {
            var b = new SpirVBuilder();
            b.Capability(1);
            b.MemoryModel(0, 1);

            uint tVoid = b.TypeVoid();
            uint tFn = b.TypeFunction(tVoid);
            uint tFloat = b.TypeFloat(32);
            uint tVec4 = b.TypeVector(tFloat, 4);
            uint tInt = b.TypeInt(32, 1);

            uint tUbo = b.TypeStruct(tVec4);
            b.Decorate(tUbo, 2); // Block
            b.MemberDecorate(tUbo, 0, 35, 0); // Offset 0

            uint ptrUbo = b.TypePointer(2, tUbo);
            uint ptrUboVec4 = b.TypePointer(2, tVec4);
            uint ptrOutVec4 = b.TypePointer(3, tVec4);

            uint uboVar = b.Variable(ptrUbo, 2);
            b.Decorate(uboVar, 34, descriptorSet); // DescriptorSet
            b.Decorate(uboVar, 33, 0); // Binding 0

            uint outColor = b.Variable(ptrOutVec4, 3);
            b.Decorate(outColor, 30, 0); // Location 0

            uint c0 = b.ConstantS32(tInt, 0);

            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint colorPtr = b.AccessChain(ptrUboVec4, uboVar, c0);
            uint color = b.Load(tVec4, colorPtr);
            b.Store(outColor, color);
            b.Return();
            b.FunctionEnd();

            b.EntryPoint(4, main, "main", outColor);
            b.ExecutionMode(main, 7); // OriginUpperLeft
            return b.Build();
        }

        public static byte[] BuildUboSeparateTextureFragmentShader()
        {
            var b = new SpirVBuilder();
            b.Capability(1);
            b.MemoryModel(0, 1);

            uint tVoid = b.TypeVoid();
            uint tFn = b.TypeFunction(tVoid);
            uint tFloat = b.TypeFloat(32);
            uint tVec2 = b.TypeVector(tFloat, 2);
            uint tVec4 = b.TypeVector(tFloat, 4);
            uint tInt = b.TypeInt(32, 1);

            uint tUbo = b.TypeStruct(tVec4);
            b.Decorate(tUbo, 2);
            b.MemberDecorate(tUbo, 0, 35, 0);

            uint tImg2D = b.TypeImage(tFloat, 1, 0, 0, 0, 1, 0); // 2D sampled image
            uint tSampler = b.TypeSampler();
            uint tSampledImg = b.TypeSampledImage(tImg2D);

            uint ptrUbo = b.TypePointer(2, tUbo);
            uint ptrUboVec4 = b.TypePointer(2, tVec4);
            uint ptrImg = b.TypePointer(0, tImg2D);
            uint ptrSampler = b.TypePointer(0, tSampler);
            uint ptrInVec2 = b.TypePointer(1, tVec2);
            uint ptrOutVec4 = b.TypePointer(3, tVec4);

            uint uboVar = b.Variable(ptrUbo, 2);
            b.Decorate(uboVar, 34, 0);
            b.Decorate(uboVar, 33, 0);

            uint texVar = b.Variable(ptrImg, 0);
            b.Decorate(texVar, 34, 0);
            b.Decorate(texVar, 33, 1);

            uint sampVar = b.Variable(ptrSampler, 0);
            b.Decorate(sampVar, 34, 0);
            b.Decorate(sampVar, 33, 2);

            uint inUv = b.Variable(ptrInVec2, 1);
            b.Decorate(inUv, 30, 0);

            uint outColor = b.Variable(ptrOutVec4, 3);
            b.Decorate(outColor, 30, 0);

            uint c0 = b.ConstantS32(tInt, 0);

            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint img = b.Load(tImg2D, texVar);
            uint samp = b.Load(tSampler, sampVar);
            uint combined = b.SampledImage(tSampledImg, img, samp);
            uint uv = b.Load(tVec2, inUv);
            uint sampled = b.ImageSampleImplicitLod(tVec4, combined, uv);
            uint tintPtr = b.AccessChain(ptrUboVec4, uboVar, c0);
            uint tint = b.Load(tVec4, tintPtr);
            uint mul = b.FMul(tVec4, sampled, tint);
            b.Store(outColor, mul);
            b.Return();
            b.FunctionEnd();

            b.EntryPoint(4, main, "main", inUv, outColor);
            b.ExecutionMode(main, 7);
            return b.Build();
        }

        public static byte[] BuildCombinedImageSamplerFragmentShader(bool runtimeArray = false)
        {
            var b = new SpirVBuilder();
            b.Capability(1);
            if (runtimeArray)
            {
                b.Capability(5302);
                b.Extension("SPV_EXT_descriptor_indexing");
            }
            b.MemoryModel(0, 1);

            uint tVoid = b.TypeVoid();
            uint tFn = b.TypeFunction(tVoid);
            uint tFloat = b.TypeFloat(32);
            uint tVec2 = b.TypeVector(tFloat, 2);
            uint tVec4 = b.TypeVector(tFloat, 4);

            uint tImg2D = b.TypeImage(tFloat, 1, 0, 0, 0, 1, 0);
            uint tSampledImg = b.TypeSampledImage(tImg2D);

            uint ptrSampledImg = b.TypePointer(0, tSampledImg);
            uint ptrInVec2 = b.TypePointer(1, tVec2);
            uint ptrOutVec4 = b.TypePointer(3, tVec4);

            uint index = runtimeArray ? b.ConstantU32(b.TypeInt(32, 0), 1) : 0;
            uint texSampVar = b.Variable(runtimeArray ? b.TypePointer(0, b.TypeRuntimeArray(tSampledImg)) : ptrSampledImg, 0);
            b.Decorate(texSampVar, 34, 0);
            b.Decorate(texSampVar, 33, 0);

            uint inUv = b.Variable(ptrInVec2, 1);
            b.Decorate(inUv, 30, 0);

            uint outColor = b.Variable(ptrOutVec4, 3);
            b.Decorate(outColor, 30, 0);

            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint combined = b.Load(tSampledImg, runtimeArray ? b.AccessChain(ptrSampledImg, texSampVar, index) : texSampVar);
            uint uv = b.Load(tVec2, inUv);
            uint sampled = b.ImageSampleImplicitLod(tVec4, combined, uv);
            b.Store(outColor, sampled);
            b.Return();
            b.FunctionEnd();

            b.EntryPoint(4, main, "main", inUv, outColor);
            b.ExecutionMode(main, 7);
            return b.Build();
        }

        public static byte[] BuildMrtTwoTargetFragmentShader()
        {
            var b = new SpirVBuilder();
            b.Capability(1);
            b.MemoryModel(0, 1);

            uint tVoid = b.TypeVoid();
            uint tFn = b.TypeFunction(tVoid);
            uint tFloat = b.TypeFloat(32);
            uint tVec4 = b.TypeVector(tFloat, 4);
            uint ptrOutVec4 = b.TypePointer(3, tVec4);

            uint out0 = b.Variable(ptrOutVec4, 3);
            uint out1 = b.Variable(ptrOutVec4, 3);
            b.Decorate(out0, 30, 0);
            b.Decorate(out1, 30, 1);

            uint c0 = b.ConstantF32(tFloat, 0.0f);
            uint c02 = b.ConstantF32(tFloat, 0.2f);
            uint c08 = b.ConstantF32(tFloat, 0.8f);
            uint c1 = b.ConstantF32(tFloat, 1.0f);
            uint col0 = b.ConstantComposite(tVec4, c1, c02, c0, c1);
            uint col1 = b.ConstantComposite(tVec4, c0, c08, c1, c1);

            uint main = b.Function(tVoid, tFn);
            b.Label();
            b.Store(out0, col0);
            b.Store(out1, col1);
            b.Return();
            b.FunctionEnd();

            b.EntryPoint(4, main, "main", out0, out1);
            b.ExecutionMode(main, 7);
            return b.Build();
        }

        public static byte[] BuildComputeRwImageAndSsboShader()
        {
            var b = new SpirVBuilder();
            b.Capability(1); // Shader
            b.MemoryModel(0, 1); // Logical, GLSL450

            uint tVoid = b.TypeVoid();
            uint tFn = b.TypeFunction(tVoid);
            uint tFloat = b.TypeFloat(32);
            uint tUint = b.TypeInt(32, 0);
            uint tInt = b.TypeInt(32, 1);
            uint tUvec2 = b.TypeVector(tUint, 2);
            uint tUvec3 = b.TypeVector(tUint, 3);
            uint tVec4 = b.TypeVector(tFloat, 4);

            // set 0 binding 0: storage image rgba8 (format = 4)
            uint tStorageImg = b.TypeImage(tFloat, 1, 0, 0, 0, 2, 4);
            uint ptrImg = b.TypePointer(0, tStorageImg);
            uint imgVar = b.Variable(ptrImg, 0);
            b.Decorate(imgVar, 34, 0);
            b.Decorate(imgVar, 33, 0);

            // set 0 binding 1: BufferBlock SSBO { uint data[]; }
            uint tRuntimeUint = b.TypeRuntimeArray(tUint);
            b.Decorate(tRuntimeUint, 6, 4); // ArrayStride 4
            uint tSsboStruct = b.TypeStruct(tRuntimeUint);
            b.Decorate(tSsboStruct, 3); // BufferBlock (SPIR-V 1.0 SSBO)
            b.MemberDecorate(tSsboStruct, 0, 35, 0); // Offset 0
            uint ptrSsbo = b.TypePointer(2, tSsboStruct);
            uint ptrSsboUint = b.TypePointer(2, tUint);
            uint ssboVar = b.Variable(ptrSsbo, 2);
            b.Decorate(ssboVar, 34, 0);
            b.Decorate(ssboVar, 33, 1);

            // BuiltIn GlobalInvocationId
            uint ptrInUvec3 = b.TypePointer(1, tUvec3);
            uint gidVar = b.Variable(ptrInUvec3, 1);
            b.Decorate(gidVar, 11, 28); // BuiltIn GlobalInvocationId

            uint c0i = b.ConstantS32(tInt, 0);
            uint c1u = b.ConstantU32(tUint, 1u);
            uint c16u = b.ConstantU32(tUint, 16u);
            uint c1000u = b.ConstantU32(tUint, 1000u);
            uint c15f = b.ConstantF32(tFloat, 15.0f);
            uint c05f = b.ConstantF32(tFloat, 0.5f);
            uint c1f = b.ConstantF32(tFloat, 1.0f);

            uint main = b.Function(tVoid, tFn);
            b.Label();
            uint gid = b.Load(tUvec3, gidVar);
            uint gx = b.CompositeExtract(tUint, gid, 0);
            uint gy = b.CompositeExtract(tUint, gid, 1);

            // Image write: vec4(gx / 15.0, gy / 15.0, 0.5, 1.0)
            uint fx = b.ConvertUToF(tFloat, gx);
            uint fy = b.ConvertUToF(tFloat, gy);
            uint r = b.FDiv(tFloat, fx, c15f);
            uint g = b.FDiv(tFloat, fy, c15f);
            uint texel = b.CompositeConstruct(tVec4, r, g, c05f, c1f);
            uint coord = b.CompositeConstruct(tUvec2, gx, gy);
            uint img = b.Load(tStorageImg, imgVar);
            b.ImageWrite(img, coord, texel);

            // SSBO write: data[gy * 16 + gx] = gy * 1000 + gx + 1
            uint rowOff = b.IMul(tUint, gy, c16u);
            uint idx = b.IAdd(tUint, rowOff, gx);
            uint yTerm = b.IMul(tUint, gy, c1000u);
            uint val0 = b.IAdd(tUint, yTerm, gx);
            uint val = b.IAdd(tUint, val0, c1u);
            uint elemPtr = b.AccessChain(ptrSsboUint, ssboVar, c0i, idx);
            b.Store(elemPtr, val);

            b.Return();
            b.FunctionEnd();

            b.EntryPoint(5, main, "main", gidVar);
            b.ExecutionMode(main, 17, 4, 4, 1); // LocalSize(4, 4, 1)
            return b.Build();
        }
    }
}
