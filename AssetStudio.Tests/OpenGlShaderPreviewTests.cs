#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using Xunit.Abstractions;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class OpenGlShaderPreviewTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private const string SmokeVs = """
        #version 330 core
        const vec2 pos[3] = vec2[3](
            vec2(-0.8, -0.8),
            vec2( 0.8, -0.8),
            vec2( 0.0,  0.8)
        );
        void main()
        {
            gl_Position = vec4(pos[gl_VertexID], 0.0, 1.0);
        }
        """;

    private const string SmokeFs = """
        #version 330 core
        layout(location = 0) out vec4 fragColor;
        void main()
        {
            fragColor = vec4(0.9, 0.6, 0.0, 1.0);
        }
        """;

    // -------------------------------------------------------------------------
    // Architecture Hygiene & Context Smoke Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void OpenGlServices_HaveZeroAvaloniaImportsAndNeverCallOpenTkLoadBindings()
    {
        var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        var openGlDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "OpenGl");
        var files = Directory.GetFiles(openGlDir, "*.cs");
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            string source = File.ReadAllText(file);
            Assert.DoesNotContain("using Avalonia", source, StringComparison.Ordinal);
            Assert.DoesNotContain("LoadBindings(", source, StringComparison.Ordinal);
            Assert.DoesNotContain("using OpenTK", source, StringComparison.Ordinal);
            Assert.DoesNotContain("OpenTK.Graphics", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OpenGlOffscreenContext_CreatesContextCompilesShaderDrawsFboAndReadsPixelsOnLinux()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var ctx = OpenGlOffscreenContext.Create();
        var caps = ctx.Capabilities;
        _output.WriteLine($"Active GL Context: {caps.MajorVersion}.{caps.MinorVersion} ({caps.Renderer}, {caps.ContextApi})");
        Assert.True(caps.SupportsGl41,
            $"Expected OpenGL 4.1+ Core, got {caps.MajorVersion}.{caps.MinorVersion} ({caps.Renderer}).");
        Assert.False(string.IsNullOrWhiteSpace(caps.Renderer));

        // Verify cross-thread Task.Run hopping with EnterScope() (matches ShaderPreviewViewModel)
        byte[] pixels = await Task.Run(() => ctx.ExecuteSmokeDraw(SmokeVs, SmokeFs, 64, 64, 0f, 0f, 1f, 1f));

        Assert.Equal(64 * 64 * 4, pixels.Length);
        // Background outside triangle should be clear blue (0, 0, 255, 255) at corner (0, 0)
        Assert.Equal(0, pixels[0]);
        Assert.Equal(0, pixels[1]);
        Assert.Equal(255, pixels[2]);
        Assert.Equal(255, pixels[3]);

        // Center pixel (32, 32) inside triangle should be orange-gold (~230, ~153, 0, 255)
        int center = (32 * 64 + 32) * 4;
        Assert.True(pixels[center] > 180, $"Expected red > 180 at center, got ({pixels[center]}, {pixels[center + 1]}, {pixels[center + 2]}, {pixels[center + 3]})");
        Assert.True(pixels[center + 1] > 100, $"Expected green > 100 at center, got ({pixels[center]}, {pixels[center + 1]}, {pixels[center + 2]}, {pixels[center + 3]})");
        Assert.True(pixels[center + 2] < 20, $"Expected blue < 20 at center, got ({pixels[center]}, {pixels[center + 1]}, {pixels[center + 2]}, {pixels[center + 3]})");
        Assert.Equal(255, pixels[center + 3]);

        // Second render on another thread pool hop must produce bit-identical pixels
        byte[] pixels2 = await Task.Run(() => ctx.ExecuteSmokeDraw(SmokeVs, SmokeFs, 64, 64, 0f, 0f, 1f, 1f));
        Assert.Equal(pixels, pixels2);
    }

    [Fact]
    public void OpenGlOffscreenContext_SoftwareFallback_WorksHeadlessOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var ctx = OpenGlOffscreenContext.Create(forceSoftware: true);
        _output.WriteLine($"Software GL Context: {ctx.Capabilities.MajorVersion}.{ctx.Capabilities.MinorVersion} ({ctx.Capabilities.Renderer}, {ctx.Capabilities.ContextApi})");
        Assert.True(ctx.Capabilities.SupportsGl41);
        Assert.True(ctx.Capabilities.IsSoftwareRenderer,
            $"Expected software renderer (llvmpipe/softpipe), got '{ctx.Capabilities.Renderer}' via {ctx.Capabilities.ContextApi}.");

        byte[] pixels = ctx.ExecuteSmokeDraw(SmokeVs, SmokeFs, 32, 32, 0f, 0f, 1f, 1f);
        int center = (16 * 32 + 16) * 4;
        Assert.True(pixels[center] > 180);
        Assert.True(pixels[center + 1] > 100);
        Assert.Equal(255, pixels[center + 3]);
    }

    [Theory]
    [InlineData(2, 1, false, false)]
    [InlineData(3, 0, true, false)]
    [InlineData(4, 1, true, false)]
    [InlineData(4, 2, true, false)]
    [InlineData(4, 3, true, true)]
    [InlineData(4, 6, true, true)]
    public void OpenGlCapabilities_DistinguishArraysFromTerrainLayerViews(
        int major, int minor, bool arrays, bool views)
    {
        var caps = new OpenGlContextCapabilities
        {
            MajorVersion = major, MinorVersion = minor, HasTexStorage3D = true, HasTextureView = true
        };
        Assert.Equal(arrays, caps.SupportsTextureArrays);
        Assert.Equal(views, caps.SupportsTerrainLayerViews);
        Assert.False((caps with { HasTexStorage3D = false }).SupportsTerrainLayerViews);
        Assert.False((caps with { HasTextureView = false }).SupportsTerrainLayerViews);
    }

    [Fact]
    public void OpenGlCapabilities_MakeOptionalFeaturesExplicit()
    {
        using var context = OpenGlOffscreenContext.Create();
        using var scope = context.EnterScope();
        var caps = context.Capabilities;
        Assert.True(caps.SupportsGl41);
        Assert.True(caps.SupportsTextureArrays);
        Assert.NotEqual(0, context.GetProcAddress("glTexImage3D"));
        Assert.NotEqual(0, context.GetProcAddress("glTexSubImage3D"));
        nint storage = context.GetProcAddress("glTexStorage3D");
        nint view = context.GetProcAddress("glTextureView");
        Assert.Equal(storage != 0, caps.HasTexStorage3D);
        Assert.Equal(view != 0, caps.HasTextureView);
        Assert.Equal(caps.SupportsGl43, caps.SupportsTerrainLayerViews);
        if (caps.SupportsGl43)
        {
            Assert.NotEqual(0, storage);
            Assert.NotEqual(0, view);
        }

        // Bindless is an optimization. A valid OpenGL context must remain
        // usable when the extension is absent.
        _output.WriteLine($"OpenGL {caps.MajorVersion}.{caps.MinorVersion}, arrays={caps.SupportsTextureArrays}, bindless={caps.SupportsBindlessTexture}");
    }

    [Fact]
    public void OpenGlOffscreenContext_PreservesActiveContextAndEglApiAcrossCreateScopeAndDispose()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var outer = OpenGlOffscreenContext.Create();
        bool isEgl = outer.Capabilities.ContextApi.StartsWith("EGL", StringComparison.OrdinalIgnoreCase);

        nint GetActiveContext() => isEgl ? QueryCurrentEglContext() : QueryCurrentGlxContext();

        // 1. Preserve an already-current desktop OpenGL context on the same thread across
        //    IsAvailable(), Create(), nested EnterScope(), and Dispose().
        using (outer.EnterScope())
        {
            nint outerHandle = GetActiveContext();
            Assert.NotEqual(0, outerHandle);
            Assert.True(outer.Gl.GetInteger(GlDispatchTable.GL_MAJOR_VERSION) >= 4);

            Assert.True(OpenGlOffscreenContext.IsAvailable(out _));
            Assert.Equal(outerHandle, GetActiveContext());

            using (var inner = OpenGlOffscreenContext.Create())
            {
                Assert.Equal(outerHandle, GetActiveContext());

                byte[] innerPixels = inner.ExecuteSmokeDraw(SmokeVs, SmokeFs, 16, 16, 0f, 1f, 0f, 1f);
                Assert.Equal(16 * 16 * 4, innerPixels.Length);
                Assert.Equal(outerHandle, GetActiveContext());
            }

            // Disposing inner must NOT unbind outer on this thread.
            Assert.Equal(outerHandle, GetActiveContext());
            outer.Gl.CheckError("outer context preserved");
            Assert.True(outer.Gl.GetInteger(GlDispatchTable.GL_MAJOR_VERSION) >= 4);
        }

        // 2. On EGL hosts (matches Avalonia's Linux UI thread using OpenGL ES), verify
        //    Create(), EnterScope(), and Dispose() preserve EGL_OPENGL_ES_API.
        if (isEgl && TryLoadEglApiHelpers(out var eglBindApi, out var eglQueryApi))
        {
            const uint eglOpenglEsApi = 0x30A0;
            uint prevApi = eglQueryApi();
            try
            {
                Assert.NotEqual(0, eglBindApi(eglOpenglEsApi));
                Assert.Equal(eglOpenglEsApi, eglQueryApi());

                Assert.True(OpenGlOffscreenContext.IsAvailable(out _));
                Assert.Equal(eglOpenglEsApi, eglQueryApi());

                using (var ctx = OpenGlOffscreenContext.Create())
                {
                    Assert.Equal(eglOpenglEsApi, eglQueryApi());
                    using (ctx.EnterScope())
                    {
                        Assert.True(ctx.Gl.GetInteger(GlDispatchTable.GL_MAJOR_VERSION) >= 4);
                    }
                    Assert.Equal(eglOpenglEsApi, eglQueryApi());
                }

                Assert.Equal(eglOpenglEsApi, eglQueryApi());
            }
            finally
            {
                if (prevApi != 0 && prevApi != 0x3038)
                {
                    eglBindApi(prevApi);
                }
            }
        }
    }

    [Fact]
    [Trait("Category", "MacOsRuntime")]
    public void OpenGlOffscreenContext_PreservesActiveCglContextAcrossCreateScopeAndDisposeOnMacOs()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        using var outer = OpenGlOffscreenContext.Create();
        Assert.Equal("CGL Core", outer.Capabilities.ContextApi);
        Assert.True(outer.Capabilities.SupportsGl41);

        using (outer.EnterScope())
        {
            nint outerHandle = OpenGlOffscreenContext.QueryCurrentMacOsCglContext();
            Assert.NotEqual(0, outerHandle);

            Assert.True(OpenGlOffscreenContext.IsAvailable(out _));
            Assert.Equal(outerHandle, OpenGlOffscreenContext.QueryCurrentMacOsCglContext());

            using (var inner = OpenGlOffscreenContext.Create())
            {
                Assert.Equal(outerHandle, OpenGlOffscreenContext.QueryCurrentMacOsCglContext());
                byte[] innerPixels = inner.ExecuteSmokeDraw(SmokeVs, SmokeFs, 16, 16, 0f, 1f, 0f, 1f);
                Assert.Equal(16 * 16 * 4, innerPixels.Length);
                Assert.Equal(outerHandle, OpenGlOffscreenContext.QueryCurrentMacOsCglContext());
            }

            Assert.Equal(outerHandle, OpenGlOffscreenContext.QueryCurrentMacOsCglContext());
            outer.Gl.CheckError("outer CGL context preserved");
        }
    }

    [Fact]
    public void ShaderPreviewFactory_RegistersAndSelectsOpenGlWhenRequested()
    {
        if (!OpenGlOffscreenContext.IsAvailable(out _))
            return;

        var factory = new ShaderPreviewRendererFactory(getOverrideSetting: static () => "opengl");
        Assert.True(factory.IsAvailable);
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, factory.PreferredBackend);
        bool available = ShaderPreviewRendererFactory.Default.IsAvailable;
        Assert.Equal(available, ShaderPreviewService.UsesShaderPreview([2019, 3, 15]));
        Assert.Equal(available, ShaderPreviewService.UsesShaderPreview([2022, 3, 10]));
        Assert.Equal(available, ShaderPreviewService.UsesShaderPreview([6000, 3, 18]));
        Assert.Equal(available, ShaderPreviewService.UsesShaderPreview([7000, 0, 0, 22]));
        Assert.False(ShaderPreviewService.UsesShaderPreview([5, 2, 5]));
    }

    [Fact]
    public void ShaderPreviewFactory_SelectsHardwareOpenGlWithoutAnOverrideWhenNoOtherApiIsAvailable()
    {
        var gl = Assert.Single(ShaderPreviewRendererFactory.GetRegisteredBackends(),
            backend => backend.Kind == ShaderPreviewBackendKind.OpenGL);
        var factory = new ShaderPreviewRendererFactory(() => [gl], static () => null);
        if (!OpenGlOffscreenContext.IsAvailable(out _))
        {
            Assert.False(factory.IsAvailable);
            return;
        }

        using var context = OpenGlOffscreenContext.Create();
        Assert.Equal(context.Capabilities.SupportsGl41, factory.IsAvailable);
        if (!factory.IsAvailable)
            return;

        using var device = factory.CreateDevice();
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, device.BackendKind);
        Assert.Equal(context.Capabilities.IsSoftwareRenderer, device.Capabilities.IsSoftwareRenderer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenGlPreviewDevice_AllFormatsClearCheckerboardMsaaResolveSubresourceCopyAndReadback(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, device.BackendKind);
        Assert.True(device.Capabilities.SupportsCompute);
        Assert.True(device.Capabilities.SupportsVertexRenderTargetArrayIndex);
        Assert.Equal(!forceGl41Profile && device.ContextCapabilities.SupportsGl43 && device.ContextCapabilities.SupportsCompute, device.UsesNativeGlCompute);

        using (device.EnterContextScope())
        {
            // 1. Validate creation of every preview texture format.
            foreach (PreviewTextureFormat fmt in Enum.GetValues<PreviewTextureFormat>())
            {
                int w = 4, h = 4;
                bool isDepth = PreviewTextureFormatInfo.IsDepthFormat(fmt);
                bool isCompressed = PreviewTextureFormatInfo.IsBlockCompressed(fmt);
                int bytes = isCompressed
                    ? PreviewTextureFormatInfo.GetBytesPerBlock(fmt)
                    : w * h * PreviewTextureFormatInfo.GetBytesPerBlock(fmt);
                var data = isDepth ? Array.Empty<byte>() : new byte[bytes];
                var usage = isDepth
                    ? PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource
                    : PreviewTextureUsage.ShaderResource;

                var tex = device.CreateTexture(new PreviewTextureDesc(w, h, fmt, usage),
                    data.Length > 0 ? data : default,
                    data.Length > 0 ? [new PreviewTextureSubresource(0, data.Length, isCompressed ? bytes : w * PreviewTextureFormatInfo.GetBytesPerBlock(fmt), data.Length)] : default);
                Assert.True(tex.IsValid);
            }

            // 2. Validate 3D and Cubemap texture creation
            var cubeData = new byte[6 * 4 * 4 * 4];
            var cubeSubs = Enumerable.Range(0, 6)
                .Select(i => new PreviewTextureSubresource(i * 64, 64, 16, 64))
                .ToArray();
            var cubeTex = device.CreateTexture(
                new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                    ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6),
                cubeData, cubeSubs);
            Assert.True(cubeTex.IsValid);

            var volData = new byte[4 * 4 * 2 * 16];
            var volTex = device.CreateTexture(
                new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba32Float, PreviewTextureUsage.ShaderResource,
                    ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: 2),
                volData, [new PreviewTextureSubresource(0, volData.Length, 4 * 16, 4 * 4 * 16)]);
            Assert.True(volTex.IsValid);

            // Validate ClearComputeOutput on 3D and Cubemap targets (including GL 4.1 FBO fallback)
            device.ClearComputeOutput(volTex);
            device.ClearComputeOutput(cubeTex);
            Assert.True(device.ContextCapabilities.SupportsGl41);
            Assert.True(device.ContextCapabilities.MaxFragmentShaderStorageBlocks >= 0);

            // 3. Validate GrabPass 8x8 checkerboard ClearFrame + RGBA8 ReadPixels (row 0 = top)
            const int size = 64;
            var color = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
            var depth = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Depth24Stencil8,
                PreviewTextureUsage.DepthStencil));

            device.ClearFrame(color, depth, size, showBackgroundPattern: true, background: 0.18f, depthValue: 1f);
            byte[] checker = device.ReadPixels(color, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(size * size * 4, checker.Length);
            int lightIdx = (4 * size + 4) * 4;
            int darkIdx = (4 * size + 12) * 4;
            Assert.InRange(checker[lightIdx], 78, 86);
            Assert.InRange(checker[lightIdx + 1], 85, 93);
            Assert.InRange(checker[lightIdx + 2], 98, 106);
            Assert.InRange(checker[darkIdx], 43, 49);
            Assert.InRange(checker[darkIdx + 1], 43, 49);
            Assert.InRange(checker[darkIdx + 2], 43, 49);

            // 4. Validate MSAA 4x clear & resolve via CopyColor
            device.RequireMultisampling(PreviewTextureFormat.Rgba8Unorm, 4);
            var msaa = device.CreateTexture(new PreviewTextureDesc(32, 32, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource, SampleCount: 4));
            var resolved = device.CreateTexture(new PreviewTextureDesc(32, 32, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
            device.ClearColor(msaa, new NumericsVector4(0.25f, 0.5f, 0.75f, 1f));
            device.CopyColor(msaa, resolved, resolveMultisample: true);
            byte[] resolvedPx = device.ReadPixels(resolved, 32, 32, PreviewTextureFormat.Rgba8Unorm);
            Assert.InRange(resolvedPx[0], 62, 66);
            Assert.InRange(resolvedPx[1], 126, 130);
            Assert.InRange(resolvedPx[2], 189, 193);
            Assert.Equal(255, resolvedPx[3]);

            // 5. Validate CopySubresource between Texture2DArray slice and Texture2D
            var arrTex = device.CreateTexture(new PreviewTextureDesc(32, 32, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                ShaderPreviewTextureDimension.Texture2DArray, MipLevels: 1, ArraySize: 2));
            device.ClearColor(arrTex, new NumericsVector4(1f, 0f, 0.5f, 1f));
            device.CopySubresource(arrTex, sourceMip: 0, sourceSlice: 1, resolved, destinationMip: 0, destinationSlice: 0);
            byte[] slicePx = device.ReadPixels(resolved, 32, 32, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(255, slicePx[0]);
            Assert.Equal(0, slicePx[1]);
            Assert.InRange(slicePx[2], 126, 130);

            // 6. Validate Depth32Float ClearDepth + ReadPixels
            var depth32 = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Depth32Float,
                PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            device.ClearDepth(depth32, 0.375f);
            byte[] depthBytes = device.ReadPixels(depth32, 16, 16, PreviewTextureFormat.Depth32Float);
            var depthFloats = MemoryMarshal.Cast<byte, float>(depthBytes);
            Assert.Equal(16 * 16, depthFloats.Length);
            Assert.InRange(depthFloats[0], 0.374f, 0.376f);

            // 7. Validate samplers, buffers & compute buffers
            var s0 = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 0));
            var s1 = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 3, Anisotropy: 4, MipBias: -0.5f, Comparison: true));
            Assert.True(s0.IsValid && s1.IsValid);

            var cb = device.CreateBuffer(new byte[64], PreviewBufferKind.Constant, mutable: true);
            device.UpdateBuffer(cb, new byte[64]);
            var sb = device.CreateBuffer(new byte[32], PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: 4);
            Assert.True(cb.IsValid && sb.IsValid);

            var compBuf = device.CreateComputeBuffer(64, 4);
            device.ClearComputeOutput(compBuf);
            Assert.True(compBuf.IsValid);
        }
    }

    // -------------------------------------------------------------------------
    // End-to-End Validation: Real Unity Fixtures & ShaderPreviewViewModel
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealUnity7Fixture_AllShadersAndMaterial_RenderNonBlankDeterministicFramesOnGl45AndGl41(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var factory = new ShaderPreviewRendererFactory(getOverrideSetting: static () => "opengl");
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var handles = manager.ProjectIndex.GetHandles().ToArray();

        var shaders = handles
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.True(shaders.Length >= 2, $"Expected Fixture_Unlit & Standard shaders, found {shaders.Length}.");

        // 1. Render every shader in the fixture (Fixture_Unlit, Standard)
        foreach (var shader in shaders)
        {
            var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);
            using var renderer = forceGl41Profile
                ? (IShaderPreviewRenderer)new ShaderPreviewRenderer(scene, new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: true))
                : factory.Create(scene);

            Assert.Equal(ShaderPreviewBackendKind.OpenGL, renderer.BackendKind);

            var frame1 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            var frame2 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            AssertValidRenderedFrame(frame1, $"{scene.ShaderName} (GL41={forceGl41Profile})", minNonBackgroundPixels: 5000);
            Assert.Equal(frame1.RgbaPixels, frame2.RgbaPixels);

            // Verify camera interaction changes output visibly:
            // Standard (lit) responds to camera orbit rotation; unlit solid sphere responds to orbit+zoom/pan.
            var movedCamera = scene.ShaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase)
                ? ShaderPreviewCamera.Default with { Yaw = 0.85f, Pitch = 0.35f, Distance = 2.6f, Pan = new NumericsVector2(0.18f, 0.12f) }
                : ShaderPreviewCamera.Default with { Yaw = 0.85f, Pitch = 0.35f };
            var movedFrame = renderer.Render(movedCamera, CancellationToken.None);
            int diffPixels = CountDifferingPixels(frame1.RgbaPixels, movedFrame.RgbaPixels, threshold: 4);
            _output.WriteLine($"{scene.ShaderName} (GL41={forceGl41Profile}, {renderer.BackendName}): diffPixels={diffPixels}");
            Assert.True(diffPixels > 500, $"Expected camera change on {scene.ShaderName} to alter >500 pixels, got {diffPixels}.");
        }

        // 2. Render real Unity 7 material (`fixture_mat`)
        var fixtureMat = Assert.IsType<Material>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "fixture_mat")));
        var matShader = ShaderPreviewService.ResolveReference(fixtureMat.m_Shader, fixtureMat.assetsFile,
            (_, _) => throw new InvalidDataException(), manager.ResolveHandle, CancellationToken.None);
        var matScene = ShaderPreviewService.Prepare(matShader, fixtureMat, (_, _) => throw new InvalidDataException(),
            manager.ResolveHandle, CancellationToken.None);
        using var matRenderer = forceGl41Profile
            ? (IShaderPreviewRenderer)new ShaderPreviewRenderer(matScene, new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: true))
            : factory.Create(matScene);

        Assert.Equal(ShaderPreviewBackendKind.OpenGL, matRenderer.BackendKind);
        var matFrame1 = matRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        var matFrame2 = matRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        AssertValidRenderedFrame(matFrame1, $"fixture_mat (GL41={forceGl41Profile})", minNonBackgroundPixels: 5000);
        Assert.Equal(matFrame1.RgbaPixels, matFrame2.RgbaPixels);

        var matRotated = matRenderer.Render(ShaderPreviewCamera.Default with { Yaw = 0.9f, Pitch = 0.4f }, CancellationToken.None);
        int matDiff = CountDifferingPixels(matFrame1.RgbaPixels, matRotated.RgbaPixels, threshold: 4);
        _output.WriteLine($"fixture_mat (GL41={forceGl41Profile}, {matRenderer.BackendName}): rotDiffPixels={matDiff}");
        Assert.True(matDiff > 500, $"Expected camera rotation on fixture_mat to alter >500 pixels, got {matDiff}.");
    }

    [Fact]
    public void RealUnity7Fixture_Gl45AndForcedGl41_ProduceMatchingRenderedOutput()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var shaders = manager.ProjectIndex.GetHandles()
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();

        foreach (var shader in shaders)
        {
            var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);

            using var gl45 = new ShaderPreviewRenderer(scene, new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false));
            using var gl41 = new ShaderPreviewRenderer(scene, new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: true));

            var f45 = gl45.Render(ShaderPreviewCamera.Default with { Yaw = 0.4f, Pitch = 0.25f }, CancellationToken.None);
            var f41 = gl41.Render(ShaderPreviewCamera.Default with { Yaw = 0.4f, Pitch = 0.25f }, CancellationToken.None);

            double mae = ComputeMeanAbsoluteChannelError(f45.RgbaPixels, f41.RgbaPixels);
            _output.WriteLine($"{shader.m_Name}: GL45 vs Forced GL41 MAE = {mae:F4} / 255");
            Assert.True(mae < 2.0, $"Expected GL 4.5 and forced GL 4.1 renders of {shader.m_Name} to closely match (MAE={mae:F4}).");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealUnity7Fixture_FontMaterial_DynamicGlyphA8UnormSwizzle_RendersVisibleGlyphs(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var handles = manager.ProjectIndex.GetHandles().ToArray();

        var atlas = Assert.IsType<Texture2D>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "Font Texture")));
        var fontMaterial = Assert.IsType<Material>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "Font Material")));
        var fontOwner = DynamicFontMaterialPreview.FindOwner(fontMaterial, atlas, manager.ResolveHandle, CancellationToken.None);
        var glyphSample = DynamicFontMaterialPreview.CreateSample(fontOwner);
        Assert.Equal(PreviewTextureFormat.A8Unorm, glyphSample.Format);
        Assert.Contains(glyphSample.Pixels, b => b > 128);

        // Render the A8Unorm dynamic font glyph atlas using an alpha-blended GUI/Text Shader pass:
        // PS samples _MainTex.aaaa (swizzled from GL_R8 -> (0, 0, 0, R) via GL_TEXTURE_SWIZZLE_RGBA)
        // and outputs (1, 1, 1, tex.a) with SrcAlpha / OneMinusSrcAlpha blending over the 0.18f backdrop.
        byte[] vs = TestDxbc.BuildFullscreenQuadVs();
        byte[] ps = TestDxbc.BuildFontAlphaTextPs();
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZWrite = false,
            ZTest = ShaderPreviewDepth.Off,
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha
        };
        var pass = new LegacyShaderPreviewPass(
            "GUI/Text Shader", "Pass0", "Always", [], state,
            new ShaderPreviewStage(vs, [], []),
            new ShaderPreviewStage(ps, [], [new ShaderPreviewTextureBinding("_MainTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)]));
        var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);
        var scene = new ShaderPreviewScene(
            "GUI/Text Shader",
            ShaderPreviewGeometry.ScreenQuad,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(pass, light)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_MainTex"] = glyphSample },
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal));

        using var renderer = new ShaderPreviewRenderer(scene, new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile));
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        int brightGlyphPixels = 0;
        int darkBackdropPixels = 0;
        for (int i = 0; i < frame.RgbaPixels.Length; i += 4)
        {
            byte r = frame.RgbaPixels[i];
            byte g = frame.RgbaPixels[i + 1];
            byte b = frame.RgbaPixels[i + 2];
            Assert.Equal(255, frame.RgbaPixels[i + 3]);
            if (r > 200 && g > 200 && b > 200) brightGlyphPixels++;
            else if (r is >= 42 and <= 50 && g is >= 42 and <= 50 && b is >= 42 and <= 50) darkBackdropPixels++;
        }

        _output.WriteLine($"Font Material A8Unorm (GL41={forceGl41Profile}): brightGlyphPixels={brightGlyphPixels}, darkBackdropPixels={darkBackdropPixels}");
        Assert.True(brightGlyphPixels > 1000, $"Expected >1000 bright white glyph pixels from A8Unorm swizzle, got {brightGlyphPixels}.");
        Assert.True(darkBackdropPixels > 10000, $"Expected >10000 dark backdrop pixels around glyphs, got {darkBackdropPixels}.");
    }

    [Fact]
    public void RealUnity7Fixture_SoftwareLlvmpipe_RendersRealShadersDeterministically()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var shaders = manager.ProjectIndex.GetHandles()
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.True(shaders.Length >= 2);

        foreach (var shader in shaders)
        {
            var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);
            using var device = new OpenGlPreviewDevice(forceSoftware: true, forceGl41Profile: false);
            Assert.True(device.Capabilities.IsSoftwareRenderer, $"Expected llvmpipe/software renderer, got {device.BackendName}.");
            using var renderer = new ShaderPreviewRenderer(scene, device);
            var frame1 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            var frame2 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            AssertValidRenderedFrame(frame1, $"Software/{scene.ShaderName}", minNonBackgroundPixels: 5000);
            Assert.Equal(frame1.RgbaPixels, frame2.RgbaPixels);
        }
    }

    [Fact]
    public async Task ShaderPreviewViewModel_RealUnity7StandardShader_RendersAsyncAndUpdatesCameraOnLinux()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var standardShader = manager.ProjectIndex.GetHandles()
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .First(s => (s.m_ParsedForm?.m_Name ?? s.m_Name).Contains("Standard", StringComparison.OrdinalIgnoreCase));

        var firstReady = new TaskCompletionSource<ShaderPreviewFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource<ShaderPreviewFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        int frameCount = 0;

        using var vm = new ShaderPreviewViewModel(action => action());
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ShaderPreviewViewModel.Error) && vm.Error != null)
            {
                firstReady.TrySetException(new InvalidOperationException($"ViewModel render failed: {vm.Error}"));
                secondReady.TrySetException(new InvalidOperationException($"ViewModel render failed: {vm.Error}"));
            }
            else if (args.PropertyName == nameof(ShaderPreviewViewModel.Frame) && vm.Frame != null)
            {
                int n = Interlocked.Increment(ref frameCount);
                if (n == 1) firstReady.TrySetResult(vm.Frame);
                else if (n == 2) secondReady.TrySetResult(vm.Frame);
            }
        };

        vm.Open(token => ShaderPreviewService.Prepare(standardShader, null, (_, _) => throw new InvalidDataException(),
            manager.ResolveHandle, token));

        var frame1 = await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(vm.Error);
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, vm.BackendKind);
        Assert.False(string.IsNullOrWhiteSpace(vm.BackendName));
        AssertValidRenderedFrame(frame1, "ViewModel/Standard (initial)", minNonBackgroundPixels: 5000);

        vm.UpdateCamera(ShaderPreviewCamera.Default with { Yaw = 0.9f, Pitch = 0.35f });
        var frame2 = await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(vm.Error);
        int diff = CountDifferingPixels(frame1.RgbaPixels, frame2.RgbaPixels, threshold: 4);
        Assert.True(diff > 500, $"Expected ViewModel camera update to change >500 pixels, got {diff}.");

        vm.Clear();
        Assert.Null(vm.Frame);
        Assert.Null(vm.BackendKind);
    }

    // -------------------------------------------------------------------------
    // End-to-End Feature Matrix: GrabPass, MSAA, MRT, LayerArray GS,
    // Compute Parity (GL 4.3+ vs CPU Interpreter), Bokeh Append+GS, ShadowCompare
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenGlShaderPreview_GrabPassCheckerboard_SamplesCapturedBackdropAndBlends(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        byte[] vs = TestDxbc.BuildFullscreenQuadVs();
        // PS samples _GrabTexture (t0, s0) and boosts Blue channel with alpha=0.5 blend over the checkerboard
        byte[] ps = TestDxbc.BuildGrabTintPs();
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Off,
            ZWrite = false,
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha
        };
        var pass = new LegacyShaderPreviewPass(
            "Test/GrabPass", "Pass0", "Always", [], state,
            new ShaderPreviewStage(vs, [], []),
            new ShaderPreviewStage(ps, [], [new ShaderPreviewTextureBinding("_GrabTexture", 0, 0, ShaderPreviewTextureDimension.Texture2D)]));
        var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);

        var scene = new ShaderPreviewScene(
            "Test/GrabPass",
            ShaderPreviewGeometry.ScreenQuad,
            IsAnimated: false,
            Operations:
            [
                new ShaderPreviewGrab("_GrabTexture", Once: true),
                new ShaderPreviewDraw(pass, light)
            ],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal));

        using var renderer = new ShaderPreviewRenderer(scene, new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile));
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        // Tile size is 384 / 8 = 48px. Tile (row=0, col=0) is light (~82, 89, 102); tile (row=0, col=1) is dark (~46, 46, 46).
        // GrabTintPs outputs (grab.r, grab.g, 1.0, 0.5) blended at 50% over backdrop:
        // => R/G preserve tile contrast (light R ~82 vs dark R ~46), while B jumps to ~0.5*255 + 0.5*bgB (>145).
        int lightIdx = (24 * ShaderPreviewService.RenderSize + 24) * 4;
        int darkIdx = (24 * ShaderPreviewService.RenderSize + 72) * 4;

        Assert.True(frame.RgbaPixels[lightIdx] > frame.RgbaPixels[darkIdx] + 25,
            $"Expected checkerboard light tile R ({frame.RgbaPixels[lightIdx]}) > dark tile R ({frame.RgbaPixels[darkIdx]}) + 25.");
        Assert.True(frame.RgbaPixels[lightIdx + 2] > 165,
            $"Expected blended grab tint blue > 165 on light tile, got {frame.RgbaPixels[lightIdx + 2]}.");
        Assert.True(frame.RgbaPixels[darkIdx + 2] > 140,
            $"Expected blended grab tint blue > 140 on dark tile, got {frame.RgbaPixels[darkIdx + 2]}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenGlShaderPreview_Msaa4xAlphaToMask_ResolvesIntermediateCoverage(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        byte[] vs = TestDxbc.BuildFullscreenQuadVs();
        // Constant green with alpha = 0.5 -> AlphaToMask covers ~2/4 MSAA samples over 0.18f gray backdrop
        byte[] ps = TestDxbc.BuildConstantColorPs(0f, 1f, 0f, 0.5f);
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Off,
            ZWrite = false,
            AlphaToMask = true
        };
        var pass = new LegacyShaderPreviewPass(
            "Test/MsaaAlphaToMask", "Pass0", "Always", [], state,
            new ShaderPreviewStage(vs, [], []),
            new ShaderPreviewStage(ps, [], []));
        var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);

        var scene = new ShaderPreviewScene(
            "Test/MsaaAlphaToMask",
            ShaderPreviewGeometry.ScreenQuad,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(pass, light)],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal));

        using var renderer = new ShaderPreviewRenderer(scene, new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile));
        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

        // Center pixel should be an MSAA resolve blend of ~50% backdrop (46,46,46) and ~50% green (0,255,0) => (~23, ~150, ~23)
        int center = (ShaderPreviewService.RenderSize / 2 * ShaderPreviewService.RenderSize + ShaderPreviewService.RenderSize / 2) * 4;
        byte r = frame.RgbaPixels[center];
        byte g = frame.RgbaPixels[center + 1];
        byte b = frame.RgbaPixels[center + 2];
        _output.WriteLine($"MSAA 4x AlphaToMask center pixel (GL41={forceGl41Profile}): RGB=({r}, {g}, {b})");
        Assert.InRange(g, 90, 215);
        Assert.True(r < 42 && b < 42, $"Expected partial MSAA coverage to lower R/B below solid backdrop 46, got ({r}, {g}, {b}).");
        Assert.Equal(255, frame.RgbaPixels[center + 3]);
    }

    [Fact]
    public void ReadPixels_ReturnsCurrentFrameAndPreservesPreviousPixels()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var device = new OpenGlPreviewDevice();
        using var context = device.EnterContextScope();
        const int width = 257, height = 129;
        const PreviewTextureUsage usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource;
        var target = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm, usage));
        device.ClearColor(target, new NumericsVector4(1, 0, 0, 1));
        byte[] first = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
        device.ClearColor(target, new NumericsVector4(0, 0, 1, 1));
        byte[] second = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(width * height * 4, first.Length);
        Assert.Equal(first.Length, second.Length);
        Assert.False(MemoryMarshal.Cast<byte, uint>(first).ContainsAnyExcept(0xff0000ffu));
        Assert.False(MemoryMarshal.Cast<byte, uint>(second).ContainsAnyExcept(0xffff0000u));
        var destination = new byte[second.Length + 2];
        destination[0] = destination[^1] = 0x5a;
        Assert.Throws<ArgumentException>(() =>
            device.ReadPixelsInto(target, width, height, PreviewTextureFormat.Rgba8Unorm, destination.AsSpan(1, second.Length - 1)));
        device.ReadPixelsInto(target, width, height, PreviewTextureFormat.Rgba8Unorm, destination.AsSpan(1, second.Length));
        Assert.True(destination.AsSpan(1, second.Length).SequenceEqual(second));
        Assert.Equal(0x5a, destination[0]);
        Assert.Equal(0x5a, destination[^1]);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            device.ReadPixels(target, width + 1, height, PreviewTextureFormat.Rgba8Unorm));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadPixels_DepthWithStencilWritesOnlyOneFloatPerPixel(bool useRedChannel)
    {
        var format = useRedChannel ? PreviewTextureFormat.R32Float : PreviewTextureFormat.Depth32Float;
        const int width = 11, height = 7;
        using var device = new OpenGlPreviewDevice();
        using var context = device.EnterContextScope();
        var target = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource,
            IncludeStencil: true));
        device.ClearDepth(target, 0.375f, clearStencil: true);
        int size = width * height * sizeof(float);
        // Include space for an erroneous packed depth/stencil transfer so a regression cannot corrupt memory.
        byte[] storage = new byte[2 * size + 8];
        storage.AsSpan().Fill(0xad);
        device.ReadPixelsInto(target, width, height, format, storage.AsSpan(4, size));
        Assert.False(storage.AsSpan(0, 4).ContainsAnyExcept((byte)0xad));
        Assert.False(storage.AsSpan(size + 4).ContainsAnyExcept((byte)0xad));
        Assert.False(MemoryMarshal.Cast<byte, float>(storage.AsSpan(4, size)).ContainsAnyExcept(0.375f));
        device.DestroyTexture(target);
    }

    [Fact]
    public void ReadPixels_PreservesDepthAndColorFormats()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var device = new OpenGlPreviewDevice();
        using var context = device.EnterContextScope();
        const int width = 5, height = 3;
        var depth = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource));
        device.ClearDepth(depth, 0.375f);
        byte[] depthPixels = device.ReadPixels(depth, width, height, PreviewTextureFormat.Depth32Float);
        Assert.False(MemoryMarshal.Cast<byte, float>(depthPixels).ContainsAnyExcept(0.375f));
        byte[] depthCopy = new byte[depthPixels.Length];
        device.ReadPixelsInto(depth, width, height, PreviewTextureFormat.Depth32Float, depthCopy);
        Assert.Equal(depthPixels, depthCopy);

        const PreviewTextureUsage usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource;
        var color = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba32Float, usage));
        device.ClearColor(color, new NumericsVector4(1.5f, 0.25f, -0.5f, 1));
        var rgba = device.ReadPixels(color, width, height, PreviewTextureFormat.Rgba32Float);
        var half = device.ReadPixels(color, width, height, PreviewTextureFormat.Rgba16Float);
        byte[] halfCopy = new byte[half.Length];
        device.ReadPixelsInto(color, width, height, PreviewTextureFormat.Rgba16Float, halfCopy);
        Assert.Equal(half, halfCopy);
        var red = device.ReadPixels(color, width, height, PreviewTextureFormat.R8Unorm);
        Assert.Equal(width * height * 16, rgba.Length);
        Assert.Equal(width * height * 8, half.Length);
        Assert.Equal(width * height, red.Length);
        Assert.Equal(1.5f, BitConverter.ToSingle(rgba, rgba.Length - 16));
        Assert.Equal((Half)(-0.5f), BitConverter.ToHalf(half, half.Length - 4));
        Assert.False(red.AsSpan().ContainsAnyExcept((byte)255));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 8)]
    public void ReportedTextureUnits_RenderEveryUnitThroughTheDriver(bool forceGl41, int extra)
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41);
        using var context = device.EnterContextScope();
        var limits = Assert.IsType<GlslTextureLimits>(device.TargetProfile.TextureLimits);
        int regular = Math.Min(limits.Pixel, limits.Combined);
        Assert.True(regular > 0);
        int count = regular + extra;
        _output.WriteLine($"GL {device.ContextCapabilities.Renderer}, pixel={limits.Pixel}, combined={limits.Combined}, bindless={limits.Bindless}");
        const int size = 8;
        var (vb, ib) = CreateFullscreenQuadBuffers(device);
        var target = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
        var description = new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
            Fragment: new ShaderPreviewStage(DxbcTranspilerTests.CreateTextureAverageShader(count), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: FullscreenQuadAttributes,
            VertexStride: QuadVertexStride);
        if (extra > 0 && !limits.Bindless)
        {
            Assert.Throws<NotSupportedException>(() => device.CreateGraphicsPipeline(description));
            return;
        }
        var pipeline = device.CreateGraphicsPipeline(description);
        device.ClearColor(target, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, 0, 0, size, size));
        device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
        for (int i = 0; i < count; i++)
        {
            byte[] color = [255, 0, (byte)(i == count - 1 ? 255 : 0), 255];
            var tex = device.CreateTexture(new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.ShaderResource), color, [new PreviewTextureSubresource(0, 4, 4, 4)]);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, i, tex);
        }
        device.DrawIndexed(6);
        var pixels = device.ReadPixels(target, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(size * size * 4, pixels.Length);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Assert.Equal(255, pixels[i]);
            Assert.Equal(0, pixels[i + 1]);
            Assert.InRange(Math.Abs(pixels[i + 2] - 255f / count), 0f, 0.51f);
            Assert.Equal(255, pixels[i + 3]);
        }
    }

    [Fact]
    public void DrawVertices_UsesBoundVertexStreamWithoutAnIndexBuffer()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var device = new OpenGlPreviewDevice(forceSoftware: null);
        using var context = device.EnterContextScope();
        const int size = 32;
        var (vertices, _) = CreateFullscreenQuadBuffers(device);
        var target = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
            Fragment: new ShaderPreviewStage(TestDxbc.BuildConstantColorPs(1f, 0f, 0f, 1f), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: FullscreenQuadAttributes,
            VertexStride: QuadVertexStride));
        device.ClearColor(target, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, 0, 0, size, size));
        device.SetVertexStreams([new(vertices, QuadVertexStride)], default);
        device.DrawVertices(3);

        byte[] pixels = device.ReadPixels(target, size, size, PreviewTextureFormat.Rgba8Unorm);
        int redPixels = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] == 255) redPixels++;
        }
        Assert.InRange(redPixels, size * (size - 1) / 2, size * (size + 1) / 2);

        device.SetVertexStreams([], default);
        Assert.Throws<InvalidOperationException>(() => device.DrawVertices(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenGlShaderPreview_MrtTwoColorTargets_WritesDistinctOutputs(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        using (device.EnterContextScope())
        {
            const int size = 32;
            var (vb, ib) = CreateFullscreenQuadBuffers(device);
            var rt0 = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var rt1 = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            device.ClearColor(rt0, NumericsVector4.Zero);
            device.ClearColor(rt1, NumericsVector4.Zero);

            byte[] vs = TestDxbc.BuildFullscreenQuadVs();
            byte[] ps = TestDxbc.BuildMrtTwoColorPs();
            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(vs, [], []),
                Fragment: new ShaderPreviewStage(ps, [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                VertexAttributes: FullscreenQuadAttributes,
                VertexStride: QuadVertexStride,
                HasSecondaryColorTarget: true));

            device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: rt0,
                DepthTarget: default,
                Pipeline: pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: size,
                ViewportHeight: size,
                SecondaryColorTarget: rt1));
            device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] px0 = device.ReadPixels(rt0, size, size, PreviewTextureFormat.Rgba8Unorm);
            byte[] px1 = device.ReadPixels(rt1, size, size, PreviewTextureFormat.Rgba8Unorm);
            int center = (16 * size + 16) * 4;

            // SV_Target0 = (1.0, 0.1, 0.2, 1.0) => (~255, ~26, ~51, 255)
            Assert.InRange(px0[center + 0], 252, 255);
            Assert.InRange(px0[center + 1], 23, 28);
            Assert.InRange(px0[center + 2], 48, 54);
            Assert.Equal(255, px0[center + 3]);

            // SV_Target1 = (0.0, 0.8, 1.0, 1.0) => (0, ~204, 255, 255)
            Assert.InRange(px1[center + 0], 0, 2);
            Assert.InRange(px1[center + 1], 201, 207);
            Assert.InRange(px1[center + 2], 252, 255);
            Assert.Equal(255, px1[center + 3]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenGlShaderPreview_VertexRenderTargetArrayIndex_SelectsDistinctSlicesOnGl45AndSynthesizedGl41Gs(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        using (device.EnterContextScope())
        {
            const int size = 32;
            var (vb, ib) = CreateFullscreenQuadBuffers(device);
            var arrTarget = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource,
                ShaderPreviewTextureDimension.Texture2DArray, MipLevels: 1, ArraySize: 2));
            var sliceReadTarget = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
            device.ClearColor(arrTarget, NumericsVector4.Zero);

            byte[] vs = TestDxbc.BuildLayerSelectVs();
            byte[] ps = TestDxbc.BuildCb0ColorPs();
            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(vs, [], []),
                Fragment: new ShaderPreviewStage(ps, [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                VertexAttributes: FullscreenQuadAttributes,
                VertexStride: QuadVertexStride,
                OutputArraySize: 2));

            var vsCb = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
            var psCb = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);

            device.SetRenderPass(new PreviewRenderPassDesc(arrTarget, default, pipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, vsCb);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, psCb);

            // Draw slice 0 = red (1, 0, 0, 1)
            device.UpdateBuffer(vsCb, PackVec4(0f, 0f, 0f, 0f));
            device.UpdateBuffer(psCb, PackVec4(1f, 0f, 0f, 1f));
            device.DrawIndexed(6);

            // Draw slice 1 = blue (0, 0.2, 1, 1)
            device.UpdateBuffer(vsCb, PackVec4(1f, 0f, 0f, 0f));
            device.UpdateBuffer(psCb, PackVec4(0f, 0.2f, 1f, 1f));
            device.DrawIndexed(6);

            int center = (16 * size + 16) * 4;

            device.CopySubresource(arrTarget, sourceMip: 0, sourceSlice: 0, sliceReadTarget, destinationMip: 0, destinationSlice: 0);
            byte[] slice0 = device.ReadPixels(sliceReadTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(255, slice0[center + 0]);
            Assert.Equal(0, slice0[center + 1]);
            Assert.Equal(0, slice0[center + 2]);
            Assert.Equal(255, slice0[center + 3]);

            device.CopySubresource(arrTarget, sourceMip: 0, sourceSlice: 1, sliceReadTarget, destinationMip: 0, destinationSlice: 0);
            byte[] slice1 = device.ReadPixels(sliceReadTarget, size, size, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(0, slice1[center + 0]);
            Assert.InRange(slice1[center + 1], 49, 53);
            Assert.Equal(255, slice1[center + 2]);
            Assert.Equal(255, slice1[center + 3]);
        }
    }

    [Fact]
    public void TranslateGraphics_SynthesizedLayerGeometryShader_MatchesAdjacentStageVaryingNames()
    {
        var translated = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            TestDxbc.BuildLayerSelectVs(),
            TestDxbc.BuildCb0ColorPs(),
            GlslTargetProfile.OpenGl41Core));

        Assert.True(translated.UsesSynthesizedLayerGeometryShader);
        Assert.NotNull(translated.Geometry);
        Assert.NotNull(translated.Fragment);

        static HashSet<string> ParseVaryings(string glsl, string direction)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var matches = System.Text.RegularExpressions.Regex.Matches(
                glsl,
                $@"layout\s*\(\s*location\s*=\s*\d+\s*\)\s*(?:(?:flat|smooth|noperspective|centroid|sample)\s+)*{direction}\s+(?:int|vec4)\s+(\w+)\s*(?:\[\s*\])?\s*;");
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                names.Add(match.Groups[1].Value);
            }
            return names;
        }

        var vsOuts = ParseVaryings(translated.Vertex.GlslSource, "out");
        var gsIns = ParseVaryings(translated.Geometry!.GlslSource, "in");
        var gsOuts = ParseVaryings(translated.Geometry.GlslSource, "out");
        var psIns = ParseVaryings(translated.Fragment!.GlslSource, "in");

        Assert.Contains("dxbc_layer_out", vsOuts);
        Assert.NotEmpty(gsIns);
        Assert.All(gsIns, name => Assert.Contains(name, vsOuts));
        Assert.NotEmpty(psIns);
        Assert.All(psIns, name => Assert.Contains(name, gsOuts));
        Assert.Empty(gsIns.Intersect(gsOuts, StringComparer.Ordinal));
    }

    [Fact]
    public void OpenGlShaderPreview_ComputeParity_RwTexture2DAndTgsmAtomicStructuredBuffer_MatchesBetweenNativeGlAndCpuInterpreter()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        byte[] nativeTexOut = RunImageScaleComputeOnDevice(forceGl41Profile: false);
        byte[] cpuTexOut = RunImageScaleComputeOnDevice(forceGl41Profile: true);
        Assert.Equal(nativeTexOut, cpuTexOut);

        // Verify expected scaled pixel values at (x=5, y=3): input=(100, 60, 100, 255) * (0.5, 1.0, 2.0, 1.0) => (~50, 60, ~200, 255)
        int sample = (3 * 8 + 5) * 4;
        Assert.InRange(nativeTexOut[sample + 0], 49, 51);
        Assert.Equal(60, nativeTexOut[sample + 1]);
        Assert.InRange(nativeTexOut[sample + 2], 199, 201);
        Assert.Equal(255, nativeTexOut[sample + 3]);

        // Test 2: TGSM + sync_g_t + atomic_iadd histogram CS -> graphics PS ld_structured (SSBO on GL 4.5+ vs TBO on GL 4.1!)
        byte[] nativeHistOut = RunTgsmHistogramComputeAndSampleOnDevice(forceGl41Profile: false);
        byte[] cpuHistOut = RunTgsmHistogramComputeAndSampleOnDevice(forceGl41Profile: true);
        Assert.Equal(nativeHistOut, cpuHistOut);

        // Expected bin counts: bin0=10, bin1=7, bin2=6, bin3=9 -> divided by 16.0 => R=10/16 (~159), G=7/16 (~112), B=6/16 (~96), A=255
        int center = (8 * 16 + 8) * 4;
        Assert.InRange(nativeHistOut[center + 0], 157, 161);
        Assert.InRange(nativeHistOut[center + 1], 110, 114);
        Assert.InRange(nativeHistOut[center + 2], 94, 98);
        Assert.Equal(255, nativeHistOut[center + 3]);
    }

    [Fact]
    public void OpenGlShaderPreview_BokehAppendBufferAndPointToQuadGs_RendersAppendedQuadOnGl43Plus()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false);
        if (!device.Capabilities.SupportsAppendBuffer)
        {
            // macOS OpenGL 4.1 Core ceiling does not expose GL 4.3 SSBO/imageLoadStore append buffers.
            Assert.False(device.ContextCapabilities.SupportsGl43);
            return;
        }

        using (device.EnterContextScope())
        {
            var (vb, ib) = CreateFullscreenQuadBuffers(device);
            var append = device.CreateAppendBuffer(capacity: 16, elementStride: 16);

            // Pass 1: Collect pass at 1x1 viewport -> appends exactly 1 point at NDC (0, 0, 0, 1) into u1
            var collectRt = device.CreateTexture(new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            var collectPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
                Fragment: new ShaderPreviewStage(TestDxbc.BuildBokehCollectPs(), [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                VertexAttributes: FullscreenQuadAttributes,
                VertexStride: QuadVertexStride,
                IsBokehCollect: true));

            device.SetRenderPass(new PreviewRenderPassDesc(collectRt, default, collectPipeline, 0, 0, 1, 1, AppendTarget: append));
            device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            // Pass 2: Draw appended point through VS (ld_structured t0[SV_VertexID]) -> GS (point -> [-0.5, 0.5] quad) -> PS (magenta)
            const int size = 32;
            var outRt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            device.ClearColor(outRt, new NumericsVector4(0f, 0f, 0f, 1f));

            var drawPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(TestDxbc.BuildBokehPointVs(), [], []),
                Fragment: new ShaderPreviewStage(TestDxbc.BuildConstantColorPs(1f, 0f, 1f, 1f), [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                VertexAttributes: [],
                VertexStride: 0,
                Geometry: new ShaderPreviewStage(TestDxbc.BuildPointToQuadGs(), [], [])));

            device.ClearBindings();
            device.SetRenderPass(new PreviewRenderPassDesc(outRt, default, drawPipeline, 0, 0, size, size));
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 0, append);
            device.DrawAppendPoints(append);

            byte[] pixels = device.ReadPixels(outRt, size, size, PreviewTextureFormat.Rgba8Unorm);
            int center = (16 * size + 16) * 4;
            // Center of quad must be bright magenta (255, 0, 255, 255)
            Assert.Equal(255, pixels[center + 0]);
            Assert.Equal(0, pixels[center + 1]);
            Assert.Equal(255, pixels[center + 2]);
            Assert.Equal(255, pixels[center + 3]);

            // Corner (0, 0) outside [-0.5, 0.5] quad must stay cleared black (0, 0, 0, 255)
            Assert.Equal(0, pixels[0]);
            Assert.Equal(0, pixels[1]);
            Assert.Equal(0, pixels[2]);
            Assert.Equal(255, pixels[3]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenGlShaderPreview_ShadowComparisonSamplerOnR32Float_EvaluatesShadowDepthMirror(bool forceGl41Profile)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        using (device.EnterContextScope())
        {
            const int size = 16;
            var (vb, ib) = CreateFullscreenQuadBuffers(device);

            // R32Float shadow map: left half = 0.2 (closer than ref 0.5 => shadowed -> 0.0), right half = 0.8 (farther => lit -> 1.0)
            var shadowFloats = new float[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    shadowFloats[y * size + x] = x < size / 2 ? 0.2f : 0.8f;
                }
            }
            byte[] shadowBytes = MemoryMarshal.AsBytes(shadowFloats.AsSpan()).ToArray();
            var shadowTex = device.CreateTexture(
                new PreviewTextureDesc(size, size, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                shadowBytes,
                [new PreviewTextureSubresource(0, shadowBytes.Length, size * sizeof(float), shadowBytes.Length)]);
            var shadowSampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1, Comparison: true));

            var outRt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            device.ClearColor(outRt, NumericsVector4.Zero);

            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
                Fragment: new ShaderPreviewStage(TestDxbc.BuildShadowComparePs(), [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                VertexAttributes: FullscreenQuadAttributes,
                VertexStride: QuadVertexStride));

            device.SetRenderPass(new PreviewRenderPassDesc(outRt, default, pipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, shadowTex);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, shadowSampler);
            device.DrawIndexed(6);

            byte[] pixels = device.ReadPixels(outRt, size, size, PreviewTextureFormat.Rgba8Unorm);
            int leftIdx = (8 * size + 3) * 4;
            int rightIdx = (8 * size + 12) * 4;
            Assert.True(pixels[leftIdx] < 10, $"Expected shadowed left pixel < 10, got {pixels[leftIdx]}.");
            Assert.True(pixels[rightIdx] > 245, $"Expected lit right pixel > 245, got {pixels[rightIdx]}.");
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static byte[] RunImageScaleComputeOnDevice(bool forceGl41Profile)
    {
        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        Assert.Equal(!forceGl41Profile && device.ContextCapabilities.SupportsGl43 && device.ContextCapabilities.SupportsCompute, device.UsesNativeGlCompute);

        using (device.EnterContextScope())
        {
            const int w = 8, h = 8;
            var inputPixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int off = (y * w + x) * 4;
                    inputPixels[off + 0] = (byte)(x * 20);
                    inputPixels[off + 1] = (byte)(y * 20);
                    inputPixels[off + 2] = 100;
                    inputPixels[off + 3] = 255;
                }
            }

            var inTex = device.CreateTexture(
                new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                inputPixels,
                [new PreviewTextureSubresource(0, inputPixels.Length, w * 4, inputPixels.Length)]);
            var outTex = device.CreateTexture(
                new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            device.ClearComputeOutput(outTex);

            var cb0 = device.CreateBuffer(PackVec4(0.5f, 1.0f, 2.0f, 1.0f), PreviewBufferKind.Constant, mutable: false);
            var csBytes = TestDxbc.BuildImageScaleComputeShader();
            var kernel = new ShaderPreviewComputeKernel("Test/ImageScale", "CSMain",
                new ShaderPreviewStage(csBytes, [], []), 4, 4, 1,
                [new ShaderPreviewComputeOutput("_Out", 0, ShaderPreviewTextureDimension.Texture2D)]);
            var pipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel));

            device.ClearBindings();
            device.BindComputePipeline(pipeline);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, cb0);
            device.SetTexture(ShaderPreviewProgramKind.Compute, 0, inTex);
            device.SetComputeOutput(0, outTex);
            device.Dispatch(2, 2, 1);

            return device.ReadPixels(outTex, w, h, PreviewTextureFormat.Rgba8Unorm);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetiringBoundComputeBuffers_PreservesOtherBindingsAcrossDispatches(bool forceGl41Profile)
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        using var context = device.EnterContextScope();
        var kernel = new ShaderPreviewComputeKernel("Test/Histogram", "CSHist",
            new ShaderPreviewStage(TestDxbc.BuildTgsmHistogramComputeShader(), [], []), 16, 1, 1,
            [new ShaderPreviewComputeOutput("_Bins", 0, null)]);
        device.BindComputePipeline(device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel)));
        var input = device.CreateBuffer(new byte[128], PreviewBufferKind.StructuredShaderResource, structureStride: 4);
        var output = device.CreateComputeBuffer(4, 4);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, input);
        device.SetComputeOutput(0, output);
        var memory = device.CaptureMemoryMetrics();
        for (int i = 0; i < 4; i++)
        {
            var stale = device.CreateComputeBuffer(4, 4);
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, stale);
            device.SetComputeOutput(1, stale);
            device.DestroyComputeBuffer(stale);
            device.DestroyComputeBuffer(stale);
            if (device.Capabilities.SupportsAppendBuffer)
            {
                var append = device.CreateAppendBuffer(4, 4);
                device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, append);
                device.DestroyAppendBuffer(append);
            }
            Assert.Equal(memory, device.CaptureMemoryMetrics());
            device.Dispatch(2, 1, 1);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnbindingResourcesWithDefaultHandles_AllowsSubsequentDrawsAndDispatches(bool forceGl41Profile)
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        using var context = device.EnterContextScope();

        var kernel = new ShaderPreviewComputeKernel("Test/Histogram", "CSHist",
            new ShaderPreviewStage(TestDxbc.BuildTgsmHistogramComputeShader(), [], []), 16, 1, 1,
            [new ShaderPreviewComputeOutput("_Bins", 0, null)]);
        device.BindComputePipeline(device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel)));

        var input = device.CreateBuffer(new byte[128], PreviewBufferKind.StructuredShaderResource, structureStride: 4);
        var output = device.CreateComputeBuffer(4, 4);
        var baselineMetrics = device.CaptureMemoryMetrics();
        var extraBuffer = device.CreateBuffer(PackVec4(1f, 1f, 1f, 1f), PreviewBufferKind.Constant, mutable: false);
        var extraTex = device.CreateTexture(
            new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            new byte[4 * 4 * 4],
            [new PreviewTextureSubresource(0, 4 * 4 * 4, 4 * 4, 4 * 4 * 4)]);
        var extraOutTex = device.CreateTexture(
            new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource));
        var extraSampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
        var extraAppend = device.Capabilities.SupportsAppendBuffer ? device.CreateAppendBuffer(4, 4) : default;

        device.ClearComputeOutput(output);
        device.ClearComputeOutput(extraOutTex);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, input);
        device.SetComputeOutput(0, output);

        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 1, extraBuffer);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 1, default);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Compute, 2, extraBuffer, 0, 16);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Compute, 2, default, 0, 0);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 1, extraTex);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 1, default);
        device.SetSampler(ShaderPreviewProgramKind.Compute, 1, extraSampler);
        device.SetSampler(ShaderPreviewProgramKind.Compute, 1, default);

        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, input);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, default(GpuBufferHandle));
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, output);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, default(GpuComputeBufferHandle));
        if (extraAppend.IsValid)
        {
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, extraAppend);
        }
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, default(GpuAppendBufferHandle));

        device.SetComputeOutput(1, output);
        device.SetComputeOutput(1, default(GpuComputeBufferHandle));
        device.SetComputeOutput(1, extraOutTex);
        device.SetComputeOutput(1, default(GpuTextureHandle));

        var staleComputeBuffer = device.CreateComputeBuffer(4, 4);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, staleComputeBuffer);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, default(GpuComputeBufferHandle));
        device.DestroyComputeBuffer(staleComputeBuffer);

        device.Dispatch(2, 1, 1);

        const int size = 8;
        var (vb, ib) = CreateFullscreenQuadBuffers(device);
        var rt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(rt, NumericsVector4.Zero);

        var cbPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
            Fragment: new ShaderPreviewStage(TestDxbc.BuildCb0ColorPs(), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: FullscreenQuadAttributes,
            VertexStride: QuadVertexStride));
        var texPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
            Fragment: new ShaderPreviewStage(TestDxbc.BuildGrabTintPs(), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: FullscreenQuadAttributes,
            VertexStride: QuadVertexStride));
        var sbPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
            Fragment: new ShaderPreviewStage(TestDxbc.BuildReadHistogramBinsPs(), [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            VertexAttributes: FullscreenQuadAttributes,
            VertexStride: QuadVertexStride));

        device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);

        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, sbPipeline, 0, 0, size, size));
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, output);
        device.DrawIndexed(6);
        byte[] histPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(size * size * 4, histPixels.Length);
        Assert.Equal(255, histPixels[0]);
        Assert.Equal(0, histPixels[1]);
        Assert.Equal(0, histPixels[2]);
        Assert.Equal(255, histPixels[3]);

        device.ClearColor(rt, new NumericsVector4(1f, 0f, 1f, 1f));
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, cbPipeline, 0, 0, size, size));
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, extraBuffer);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, default);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, extraBuffer, 0, 16);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, default, 0, 0);
        device.DestroyBuffer(extraBuffer);
        var metricsBeforeCbFallback = device.CaptureMemoryMetrics();
        device.DrawIndexed(6);
        Assert.Equal(metricsBeforeCbFallback, device.CaptureMemoryMetrics());
        byte[] unboundCbPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(size * size * 4, unboundCbPixels.Length);
        for (int i = 0; i < unboundCbPixels.Length; i += 4)
        {
            Assert.Equal(0, unboundCbPixels[i]);
            Assert.Equal(0, unboundCbPixels[i + 1]);
            Assert.Equal(0, unboundCbPixels[i + 2]);
            Assert.Equal(0, unboundCbPixels[i + 3]);
        }

        device.ClearColor(rt, new NumericsVector4(1f, 0f, 1f, 1f));
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, texPipeline, 0, 0, size, size));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, extraTex);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, extraSampler);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, default);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, default);
        device.DestroyTexture(extraTex);
        device.DestroySampler(extraSampler);
        var metricsBeforeTexFallback = device.CaptureMemoryMetrics();
        device.DrawIndexed(6);
        Assert.Equal(metricsBeforeTexFallback, device.CaptureMemoryMetrics());
        byte[] unboundTexPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(size * size * 4, unboundTexPixels.Length);
        for (int i = 0; i < unboundTexPixels.Length; i += 4)
        {
            Assert.Equal(0, unboundTexPixels[i]);
            Assert.Equal(0, unboundTexPixels[i + 1]);
            Assert.Equal(255, unboundTexPixels[i + 2]);
            Assert.InRange(unboundTexPixels[i + 3], 127, 128);
        }

        device.ClearColor(rt, new NumericsVector4(1f, 0f, 1f, 1f));
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, sbPipeline, 0, 0, size, size));
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, input);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, default(GpuBufferHandle));
        var metricsBeforeSbFallback = device.CaptureMemoryMetrics();
        device.DrawIndexed(6);
        Assert.Equal(metricsBeforeSbFallback, device.CaptureMemoryMetrics());
        byte[] unboundSbPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(size * size * 4, unboundSbPixels.Length);
        for (int i = 0; i < unboundSbPixels.Length; i += 4)
        {
            Assert.Equal(0, unboundSbPixels[i]);
            Assert.Equal(0, unboundSbPixels[i + 1]);
            Assert.Equal(0, unboundSbPixels[i + 2]);
            Assert.Equal(255, unboundSbPixels[i + 3]);
        }

        device.ClearColor(rt, new NumericsVector4(1f, 0f, 1f, 1f));
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, sbPipeline, 0, 0, size, size));
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, output);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, default(GpuComputeBufferHandle));
        device.DrawIndexed(6);
        byte[] unboundComputeSbPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        for (int i = 0; i < unboundComputeSbPixels.Length; i += 4)
        {
            Assert.Equal(0, unboundComputeSbPixels[i]);
            Assert.Equal(0, unboundComputeSbPixels[i + 1]);
            Assert.Equal(0, unboundComputeSbPixels[i + 2]);
            Assert.Equal(255, unboundComputeSbPixels[i + 3]);
        }

        device.ClearColor(rt, new NumericsVector4(1f, 0f, 1f, 1f));
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, sbPipeline, 0, 0, size, size));
        if (extraAppend.IsValid)
        {
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, extraAppend);
        }
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, default(GpuAppendBufferHandle));
        if (extraAppend.IsValid)
        {
            device.DestroyAppendBuffer(extraAppend);
        }
        device.DestroyTexture(extraOutTex);
        device.DrawIndexed(6);
        byte[] unboundAppendSbPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        for (int i = 0; i < unboundAppendSbPixels.Length; i += 4)
        {
            Assert.Equal(0, unboundAppendSbPixels[i]);
            Assert.Equal(0, unboundAppendSbPixels[i + 1]);
            Assert.Equal(0, unboundAppendSbPixels[i + 2]);
            Assert.Equal(255, unboundAppendSbPixels[i + 3]);
        }

        var greenCb = device.CreateBuffer(PackVec4(0f, 1f, 0f, 1f), PreviewBufferKind.Constant, mutable: false);
        device.ClearColor(rt, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, cbPipeline, 0, 0, size, size));
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, greenCb);
        device.DrawIndexed(6);
        byte[] finalPixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(size * size * 4, finalPixels.Length);
        for (int i = 0; i < finalPixels.Length; i += 4)
        {
            Assert.Equal(0, finalPixels[i]);
            Assert.Equal(255, finalPixels[i + 1]);
            Assert.Equal(0, finalPixels[i + 2]);
            Assert.Equal(255, finalPixels[i + 3]);
        }

        device.DestroyBuffer(greenCb);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        device.DestroyTexture(rt);
        Assert.Equal(baselineMetrics, device.CaptureMemoryMetrics());
    }

    private static byte[] RunTgsmHistogramComputeAndSampleOnDevice(bool forceGl41Profile)
    {
        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        Assert.Equal(!forceGl41Profile && device.ContextCapabilities.SupportsGl43 && device.ContextCapabilities.SupportsCompute, device.UsesNativeGlCompute);

        using (device.EnterContextScope())
        {
            uint[] inputValues =
            [
                0, 0, 2, 3, 0, 0, 1, 2, 3, 3, 3, 1, 0, 2, 0, 3,
                1, 1, 1, 0, 3, 2, 0, 0, 1, 2, 3, 0, 1, 2, 3, 3
            ];
            var inBuf = device.CreateBuffer(MemoryMarshal.AsBytes(inputValues.AsSpan()), PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: 4);
            var outBuf = device.CreateComputeBuffer(elementCount: 4, elementStride: 4);
            device.ClearComputeOutput(outBuf);

            byte[] csBytes = TestDxbc.BuildTgsmHistogramComputeShader();
            var kernel = new ShaderPreviewComputeKernel("Test/Histogram", "CSHist",
                new ShaderPreviewStage(csBytes, [], []), 16, 1, 1,
                [new ShaderPreviewComputeOutput("_Bins", 0, null)]);
            var computePipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel));

            device.ClearBindings();
            device.BindComputePipeline(computePipeline);
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, inBuf);
            device.SetComputeOutput(0, outBuf);
            device.Dispatch(2, 1, 1);

            // Render a 16x16 quad reading the 4 histogram uints from outBuf via PS ld_structured
            // (exercises SSBO on GL 4.5+ AND usamplerBuffer TBO on forced GL 4.1!)
            const int size = 16;
            var (vb, ib) = CreateFullscreenQuadBuffers(device);
            var outRt = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            device.ClearColor(outRt, NumericsVector4.Zero);

            var psPipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(TestDxbc.BuildFullscreenQuadVs(), [], []),
                Fragment: new ShaderPreviewStage(TestDxbc.BuildReadHistogramBinsPs(), [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                VertexAttributes: FullscreenQuadAttributes,
                VertexStride: QuadVertexStride));

            device.ClearBindings();
            device.SetRenderPass(new PreviewRenderPassDesc(outRt, default, psPipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, outBuf);
            device.DrawIndexed(6);

            return device.ReadPixels(outRt, size, size, PreviewTextureFormat.Rgba8Unorm);
        }
    }

    private static void AssertValidRenderedFrame(ShaderPreviewFrame frame, string label, int minNonBackgroundPixels)
    {
        Assert.Equal(ShaderPreviewService.RenderSize, frame.Width);
        Assert.Equal(ShaderPreviewService.RenderSize, frame.Height);
        Assert.Equal(ShaderPreviewService.RenderSize * ShaderPreviewService.RenderSize * 4, frame.RgbaPixels.Length);

        int nonBackground = 0;
        var distinctColors = new HashSet<uint>();
        for (int i = 0; i < frame.RgbaPixels.Length; i += 4)
        {
            byte r = frame.RgbaPixels[i];
            byte g = frame.RgbaPixels[i + 1];
            byte b = frame.RgbaPixels[i + 2];
            byte a = frame.RgbaPixels[i + 3];
            Assert.Equal(255, a);

            // Background clear is 0.18f (~46)
            if (Math.Abs(r - 46) > 3 || Math.Abs(g - 46) > 3 || Math.Abs(b - 46) > 3)
            {
                nonBackground++;
                if (distinctColors.Count < 32)
                {
                    distinctColors.Add(((uint)r << 16) | ((uint)g << 8) | b);
                }
            }
        }

        Assert.True(nonBackground >= minNonBackgroundPixels,
            $"[{label}] Expected at least {minNonBackgroundPixels} non-background pixels, got {nonBackground}.");
        Assert.True(distinctColors.Count >= 1, $"[{label}] Expected foreground colors distinct from backdrop.");
    }

    private static int CountDifferingPixels(byte[] a, byte[] b, int threshold)
    {
        Assert.Equal(a.Length, b.Length);
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > threshold ||
                Math.Abs(a[i + 1] - b[i + 1]) > threshold ||
                Math.Abs(a[i + 2] - b[i + 2]) > threshold)
            {
                count++;
            }
        }
        return count;
    }

    private static double ComputeMeanAbsoluteChannelError(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }
        return (double)sum / a.Length;
    }

    private static byte[] PackVec4(float x, float y, float z, float w)
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(0), x);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4), y);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8), z);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12), w);
        return bytes;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint NativeGetCurrentContextDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EglBindApiDelegate(uint api);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint EglQueryApiDelegate();

    private static nint QueryCurrentEglContext()
    {
        if (!NativeLibrary.TryLoad("libEGL.so.1", out nint lib) && !NativeLibrary.TryLoad("libEGL.so", out lib))
        {
            return 0;
        }
        return NativeLibrary.TryGetExport(lib, "eglGetCurrentContext", out nint ptr)
            ? Marshal.GetDelegateForFunctionPointer<NativeGetCurrentContextDelegate>(ptr)()
            : 0;
    }

    private static nint QueryCurrentGlxContext()
    {
        if (!NativeLibrary.TryLoad("libGL.so.1", out nint lib) && !NativeLibrary.TryLoad("libGL.so", out lib))
        {
            return 0;
        }
        return NativeLibrary.TryGetExport(lib, "glXGetCurrentContext", out nint ptr)
            ? Marshal.GetDelegateForFunctionPointer<NativeGetCurrentContextDelegate>(ptr)()
            : 0;
    }

    private static bool TryLoadEglApiHelpers(out EglBindApiDelegate bindApi, out EglQueryApiDelegate queryApi)
    {
        bindApi = null!;
        queryApi = null!;
        if (!NativeLibrary.TryLoad("libEGL.so.1", out nint lib) && !NativeLibrary.TryLoad("libEGL.so", out lib))
        {
            return false;
        }
        if (!NativeLibrary.TryGetExport(lib, "eglBindAPI", out nint bindPtr) ||
            !NativeLibrary.TryGetExport(lib, "eglQueryAPI", out nint queryPtr))
        {
            return false;
        }
        bindApi = Marshal.GetDelegateForFunctionPointer<EglBindApiDelegate>(bindPtr);
        queryApi = Marshal.GetDelegateForFunctionPointer<EglQueryApiDelegate>(queryPtr);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct QuadVertex(NumericsVector4 Position, NumericsVector2 Uv);

    private const int QuadVertexStride = 24;

    private static readonly PreviewVertexAttribute[] FullscreenQuadAttributes =
    [
        new("POSITION", SemanticIndex: 0, ByteOffset: 0, ComponentCount: 4),
        new("TEXCOORD", SemanticIndex: 0, ByteOffset: 16, ComponentCount: 2)
    ];

    private static (GpuBufferHandle Vb, GpuBufferHandle Ib) CreateFullscreenQuadBuffers(OpenGlPreviewDevice device)
    {
        QuadVertex[] verts =
        [
            new(new NumericsVector4(-1f, -1f, 0f, 1f), new NumericsVector2(0f, 1f)),
            new(new NumericsVector4( 1f, -1f, 0f, 1f), new NumericsVector2(1f, 1f)),
            new(new NumericsVector4( 1f,  1f, 0f, 1f), new NumericsVector2(1f, 0f)),
            new(new NumericsVector4(-1f,  1f, 0f, 1f), new NumericsVector2(0f, 0f))
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var vb = device.CreateBuffer<QuadVertex>(verts, PreviewBufferKind.Vertex, mutable: false);
        var ib = device.CreateBuffer<uint>(indices, PreviewBufferKind.Index, mutable: false);
        return (vb, ib);
    }

    // -------------------------------------------------------------------------
    // Minimal Synthetic SM4/SM5 DXBC Builder for Live OpenGL Execution Tests
    // -------------------------------------------------------------------------

    private static class TestDxbc
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        public static byte[] BuildFullscreenQuadVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildConstantColorPs(float r, float g, float b, float a)
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(r), FloatBits(g), FloatBits(b), FloatBits(a))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildFontAlphaTextPs()
        {
            // Samples t0/s0 at v1.xy -> outputs (1.0, 1.0, 1.0, sample.a)
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpImm4(FloatBits(1f), FloatBits(1f), FloatBits(1f), FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpSrcSelect(DxbcOperandType.Temp, 0, 3)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildGrabTintPs()
        {
            // Samples _GrabTexture (t0, s0) at v1.xy -> outputs (grab.r, grab.g, 1.0, 0.5)
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x3), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xC), OpImm4(0, 0, FloatBits(1f), FloatBits(0.5f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildMrtTwoColorPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(1f), FloatBits(0.1f), FloatBits(0.2f), FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpImm4(FloatBits(0f), FloatBits(0.8f), FloatBits(1f), FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildLayerSelectVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3),
                new("SV_RenderTargetArrayIndex", 0, DxbcSystemValue.RenderTargetArrayIndex, DxbcComponentType.UInt32, 2, 0x1)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 2, 0x1), (uint)DxbcSystemValue.RenderTargetArrayIndex]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.FtoI, 0, [OpReg(DxbcOperandType.Output, 2, 0x1), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildCb0ColorPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildImageScaleComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [4u, 4u, 1u]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 0x5555u]);

            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSystemVec(DxbcOperandType.InputThreadId)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0xC), OpImm4(0, 0, 0, 0)]);
            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 1), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.StoreUavTyped, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildTgsmHistogramComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [16u, 1u, 1u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclTgsmStructured, 0, [OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), 4u, 16u]);

            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.ThreadGroupSharedMemory, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0), OpImm1(0), OpImm1(0)]);
            EmitInst(body, DxbcOpcode.Sync, 3u, []);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadId, 0), OpImm1(0), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.And, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(0)]);
            EmitInst(body, DxbcOpcode.AtomicIAdd, 0, [OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpSrc(DxbcOperandType.Temp, 0), OpImm1(1)]);
            EmitInst(body, DxbcOpcode.Sync, 3u, []);
            EmitInst(body, DxbcOpcode.ULt, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0), OpImm1(4)]);
            EmitInst(body, DxbcOpcode.If, 1u << 7, [OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 1, 2), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0), OpImm1(0), OpSrcSelect(DxbcOperandType.ThreadGroupSharedMemory, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(0)]);
            EmitInst(body, DxbcOpcode.AtomicIAdd, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpSrc(DxbcOperandType.Temp, 0), OpSrcSelect(DxbcOperandType.Temp, 1, 1)]);
            EmitInst(body, DxbcOpcode.EndIf, 0, []);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildReadHistogramBinsPs()
        {
            // Reads uint bins t0[0], t0[1], t0[2] via ld_structured -> utof -> mul by 1/16 -> outputs (b0/16, b1/16, b2/16, 1.0)
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpImm1(0), OpImm1(0), OpSrcSelect(DxbcOperandType.Resource, 0, 0)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(1), OpImm1(0), OpSrcSelect(DxbcOperandType.Resource, 0, 0)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 4), OpImm1(2), OpImm1(0), OpSrcSelect(DxbcOperandType.Resource, 0, 0)]);
            EmitInst(body, DxbcOpcode.UtoF, 0, [OpReg(DxbcOperandType.Temp, 1, 0x7), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrc(DxbcOperandType.Temp, 1), OpImm4(FloatBits(1f / 16f), FloatBits(1f / 16f), FloatBits(1f / 16f), 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildBokehCollectPs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 1), 16u]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.ImmAtomicAlloc, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSimple(DxbcOperandType.UnorderedAccessView, 1)]);
            // Store center point (0, 0, 0, 1) at appended index
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(0), OpImm4(0, 0, 0, FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(0, 0, 0, FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildBokehPointVs()
        {
            // Reads SV_VertexID -> ld_structured o0, v0.x, 0, t0
            var inputs = new List<SigSpec>
            {
                new("SV_VertexID", 0, DxbcSystemValue.VertexId, DxbcComponentType.UInt32, 0, 0x1)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 16u]);
            EmitInst(body, DxbcOpcode.DclInputSiv, 0, [OpReg(DxbcOperandType.Input, 0, 0x1), (uint)DxbcSystemValue.VertexId]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 0, 0), OpImm1(0), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpImm4(0, 0, 0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildPointToQuadGs()
        {
            // Expands input point center v[0][0] into a [-0.5, 0.5] quad (triangle strip of 4 vertices)
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclGsInputPrimitive, (uint)DxbcPrimitiveTopologyType.Point, []);
            EmitInst(body, DxbcOpcode.DclGsOutputPrimitiveTopology, (uint)DxbcOutputTopology.TriangleStrip, []);
            EmitInst(body, DxbcOpcode.DclMaxOutputVertexCount, 0, [4u]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);

            (float dx, float dy)[] corners = [(-0.5f, -0.5f), (0.5f, -0.5f), (-0.5f, 0.5f), (0.5f, 0.5f)];
            foreach (var (dx, dy) in corners)
            {
                EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpInput2D(0, 0), OpImm4(FloatBits(dx), FloatBits(dy), 0, 0)]);
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpImm4(0, 0, 0, 0)]);
                EmitInst(body, DxbcOpcode.Emit, 0, []);
            }
            EmitInst(body, DxbcOpcode.Cut, 0, []);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Geometry, 4, 0, inputs, outputs, body);
        }

        public static byte[] BuildShadowComparePs()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 1u /* comparison */, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.SampleCLz, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(FloatBits(0.5f))]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x7), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0x8), OpImm1(FloatBits(1f))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSimple(DxbcOperandType type, uint slot) =>
            [0u | ((uint)type << 12) | (1u << 20), slot];

        private static uint[] OpSystemVec(DxbcOperandType type) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12)];

        private static uint[] OpSystemVecSelect(DxbcOperandType type, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12)];

        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];

        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

        private static uint[] OpInput2D(uint vertexIdx, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.Input << 12) | (2u << 20), vertexIdx, reg];

        private static uint[] OpImm1(uint value) =>
            [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];

        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var p in parts)
            {
                if (p is uint u) words.Add(u);
                else if (p is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            }
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
