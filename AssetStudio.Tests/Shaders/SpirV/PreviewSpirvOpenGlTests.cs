using System;
using System.Collections.Generic;
using System.Linq;
using NumericsVector4 = System.Numerics.Vector4;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class PreviewSpirvOpenGlTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Graphics")]
    public void SharedDeviceExposesOnlyTheRequestedSpirvRoute()
    {
        using var pool = new SharedPreviewDevicePool(key =>
            new OpenGlPreviewDevice(null, false, null, enableProgramBinaryDiskCache: false) { TranslateSpirv = key.TranslateSpirv });
        var key = SharedPreviewDeviceKey.Default.ForPreview("OpenGL", false, false);
        using (var direct = pool.AcquireLease(key))
            Assert.False(direct.Device.TranslatesSpirvGraphics);
        using (var lease = pool.AcquireLease(key.ForPreview("OpenGL", true, true)))
        {
            Assert.True(lease.Device.TranslatesSpirvGraphics);
            Assert.False(lease.Device.Capabilities.SupportsNativeSpirV);
            var stage = new ShaderPreviewStage(ShaderSamples.Position(), [], [])
                { VertexChannels = new Dictionary<int, int> { [0] = 0 } };
            var pass = new LegacyShaderPreviewPass("Lease", "Colors", "Always", [],
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                stage, new ShaderPreviewStage(ShaderSamples.Colors(), [], []));
            var light = new ShaderPreviewLight(System.Numerics.Vector3.UnitY, System.Numerics.Vector3.One);
            var scene = new ShaderPreviewScene(pass.ShaderName, ShaderPreviewGeometry.ScreenQuad, false,
                [new ShaderPreviewDraw(pass, light)], System.Numerics.Vector3.Zero, [light], new Dictionary<string, NumericsVector4>(),
                new Dictionary<string, ShaderPreviewTexture>(), [], BuiltInLightingPass.None, null, new HashSet<string>());
            using var renderer = new ShaderPreviewRenderer(scene, lease.Device);
            var frame = renderer.Render(ShaderPreviewCamera.Default, default);
            Assert.Equal(new byte[] { 255, 0, 0, 255 }, frame.RgbaPixels.AsSpan(0, 4).ToArray());
        }
        using var again = pool.AcquireLease(key);
        Assert.False(again.Device.TranslatesSpirvGraphics);
        Assert.Equal(2, pool.DeviceCreationCount);
        Assert.Equal(1, pool.LeaseReuseCount);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void MaterialPreviewUsesGeneratedCodeAndReusesItsResidentPipeline()
    {
        var vertex = new ShaderPreviewStage(ShaderSamples.Position(), [], [])
            { VertexChannels = new Dictionary<int, int> { [0] = 0 } };
        var pass = new LegacyShaderPreviewPass("Preview", "Sparse colors", "Always", [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            vertex, new ShaderPreviewStage(ShaderSamples.Colors(), [], []));
        var light = new ShaderPreviewLight(System.Numerics.Vector3.UnitY, System.Numerics.Vector3.One);
        var scene = new ShaderPreviewScene(pass.ShaderName, ShaderPreviewGeometry.ScreenQuad, false,
            [new ShaderPreviewDraw(pass, light)], System.Numerics.Vector3.Zero, [light], new Dictionary<string, NumericsVector4>(),
            new Dictionary<string, ShaderPreviewTexture>(), [], BuiltInLightingPass.None, null, new HashSet<string>());
        var device = new OpenGlPreviewDevice(null, false, null, enableProgramBinaryDiskCache: false) { TranslateSpirv = true };
        using var renderer = new ShaderPreviewRenderer(scene, device);
        var first = renderer.Render(ShaderPreviewCamera.Default, default);
        int center = (first.Height / 2 * first.Width + first.Width / 2) * 4;
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, first.RgbaPixels.AsSpan(center, 4).ToArray());
        var compiled = device.ProgramsCompiled;
        var hits = device.ProgramCacheHits;
        Assert.Equal(1, compiled);
        var second = renderer.Render(ShaderPreviewCamera.Default, default);
        Assert.True(first.RgbaPixels.AsSpan().SequenceEqual(second.RgbaPixels));
        Assert.Equal(compiled, device.ProgramsCompiled);
        Assert.Equal(hits, device.ProgramCacheHits);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void GeneratedPairRendersBothLocationsAndPreservesTheGap()
    {
        var vertex = new ShaderPreviewStage(ShaderSamples.Position(), [], [])
        {
            VertexChannels = new Dictionary<int, int> { [0] = 0 }
        };
        var fragment = new ShaderPreviewStage(ShaderSamples.Colors(), [], []);
        var inputs = ShaderPreviewRenderer.ExtractVertexAttributes(vertex, false, false);
        var state = new ShaderPreviewState { ZTest = ShaderPreviewDepth.Off, ZWrite = false, Cull = ShaderPreviewCull.Off };
        var desc = new PreviewGraphicsPipelineDesc(vertex, fragment, state, inputs, 16, ColorTargetCount: 3,
            ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba8Unorm]);
        using var device = new OpenGlPreviewDevice(null, false, null, enableProgramBinaryDiskCache: false) { TranslateSpirv = true };
        using var scope = device.EnterContextScope();
        output.WriteLine($"{device.ContextCapabilities.Renderer}, {device.ContextCapabilities.VersionString}, software={device.Capabilities.IsSoftwareRenderer}");
        var pipeline = device.CreateGraphicsPipeline(desc);
        var compiled = device.ProgramsCompiled;
        Assert.Equal(1, compiled);
        var second = device.CreateGraphicsPipeline(desc);
        Assert.Equal(compiled, device.ProgramsCompiled);
        Assert.Equal(1, device.ProgramCacheHits);
        device.DestroyGraphicsPipeline(second);
        const int size = 8;
        var target = new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource);
        var a = device.CreateTexture(target);
        var gap = device.CreateTexture(target);
        var b = device.CreateTexture(target);
        var vertices = device.CreateBuffer<NumericsVector4>([new(-1, -1, 0.5f, 1), new(3, -1, 0.5f, 1), new(-1, 3, 0.5f, 1)], PreviewBufferKind.Vertex);
        var indices = device.CreateBuffer<uint>([0, 1, 2], PreviewBufferKind.Index);
        device.ClearColor(a, NumericsVector4.Zero);
        device.ClearColor(gap, new NumericsVector4(0, 0, 1, 1));
        device.ClearColor(b, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(a, default, pipeline, 0, 0, size, size,
            SecondaryColorTarget: gap, AdditionalColorTargets: [b]));
        device.SetGeometry(vertices, indices, 16, PreviewPrimitiveTopology.TriangleList);
        device.DrawIndexed(3);
        Check(a, [255, 0, 0, 255]);
        Check(gap, [0, 0, 255, 255]);
        Check(b, [0, 255, 0, 255]);
        device.ClearColor(b, NumericsVector4.Zero);
        Assert.Throws<Xunit.Sdk.TrueException>(() => Check(b, [0, 255, 0, 255]));

        void Check(GpuTextureHandle texture, byte[] expected)
        {
            var pixels = device.ReadPixels(texture, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(size * size * 4, pixels.Length);
            for (int i = 0; i < pixels.Length; i += 4)
                Assert.True(pixels.AsSpan(i, 4).SequenceEqual(expected), $"Incorrect attachment pixel {i / 4} ({Convert.ToHexString(pixels, i, 4)}).");
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void GlName(uint name);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void GlPair(uint target, uint buffer);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void GlTriple(uint x, uint y, uint z);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Upload(uint target, nint size, nint data, uint usage);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Download(uint target, nint offset, nint size, nint data);

    [Fact]
    [Trait("Category", "Graphics")]
    public void GeneratedKernelUpdatesOnlyTheDispatchedElements()
    {
        var query = PreviewSpirv.Resolve(new ShaderPreviewStage(ShaderSamples.Kernel(), [], []), ShaderPreviewProgramKind.Compute);
        var generated = PreviewSpirv.Require(query.Emit(ShaderTarget.Glsl));
        var binding = Assert.Single(generated.Bindings);
        Assert.Equal(0u, binding.Binding);
        Assert.Equal(0u, binding.Set);
        Assert.Equal(new uint[] { 1, 1, 1 }, query.Interface.WorkgroupSize.ToArray());
        using var context = OpenGlOffscreenContext.Create();
        using var scope = context.EnterScope();
        output.WriteLine($"{context.Capabilities.Renderer}, {context.Capabilities.VersionString}, software={context.Capabilities.IsSoftwareRenderer}");
        T Proc<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(context.GetProcAddress(name));
        var use = Proc<GlName>("glUseProgram");
        var bind = Proc<GlPair>("glBindBuffer");
        var bindBase = Proc<GlTriple>("glBindBufferBase");
        var upload = Proc<Upload>("glBufferData");
        var download = Proc<Download>("glGetBufferSubData");
        var dispatch = Proc<GlTriple>("glDispatchCompute");
        var barrier = Proc<GlName>("glMemoryBarrier");
        var deleteShader = Proc<GlName>("glDeleteShader");
        var deleteProgram = Proc<GlName>("glDeleteProgram");
        const uint storage = GlDispatchTable.GL_SHADER_STORAGE_BUFFER;
        uint shader = context.Gl.CompileShaderStage(GlDispatchTable.GL_COMPUTE_SHADER, generated.Text);
        uint program = 0, buffer = 0;
        try
        {
            program = context.Gl.LinkProgramStages([shader]);
            use(program);
            buffer = context.Gl.GenBuffer();
            bind(storage, buffer);
            uint[] values = [0, 1, 7, 15, 0x12345678, 0xcafef00d];
            var pinned = GCHandle.Alloc(values, GCHandleType.Pinned);
            try
            {
                int bytes = values.Length * sizeof(uint);
                upload(storage, bytes, pinned.AddrOfPinnedObject(), GlDispatchTable.GL_DYNAMIC_DRAW);
                bindBase(storage, binding.Slot, buffer);
                dispatch(4, 1, 1);
                barrier(GlDispatchTable.GL_BUFFER_UPDATE_BARRIER_BIT);
                download(storage, 0, bytes, pinned.AddrOfPinnedObject());
                context.Gl.CheckError("SPIR-V compute readback");
                Assert.Equal(new uint[] { 1, 4, 22, 46, 0x12345678, 0xcafef00d }, values);
            }
            finally
            {
                pinned.Free();
            }
        }
        finally
        {
            use(0);
            if (buffer != 0) context.Gl.DeleteBuffer(buffer);
            if (program != 0) deleteProgram(program);
            deleteShader(shader);
        }
    }
}
