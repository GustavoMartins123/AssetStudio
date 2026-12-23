#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests
{
    public sealed class ShaderPreviewAbstractionTests
    {
        [Fact]
        public void PreviewTextureFormat_AllFormatsHaveMetadataAndDxgiMapping()
        {
            var formats = Enum.GetValues<PreviewTextureFormat>();
            Assert.Equal(36, formats.Length);
            Assert.Equal(4, PreviewTextureFormatInfo.GetBytesPerBlock(PreviewTextureFormat.R11G11B10Float));
            Assert.Equal(26, D3D11PreviewDevice.ToDxgiFormat(PreviewTextureFormat.R11G11B10Float));
            Assert.Equal(16, PreviewTextureFormatInfo.GetBytesPerBlock(PreviewTextureFormat.Bc2Unorm));
            Assert.Equal(74, D3D11PreviewDevice.ToDxgiFormat(PreviewTextureFormat.Bc2Unorm));
            Assert.True(PreviewTextureFormatInfo.IsBlockCompressed(PreviewTextureFormat.Bc2Unorm));

            var dxgiCodes = new HashSet<int>();
            int mobileCompressedCount = 0;
            foreach (var format in formats)
            {
                int bytesPerBlock = PreviewTextureFormatInfo.GetBytesPerBlock(format);
                Assert.True(bytesPerBlock is 1 or 2 or 4 or 8 or 16, $"Unexpected block size {bytesPerBlock} for {format}.");

                int blockWidth = PreviewTextureFormatInfo.GetBlockWidth(format);
                int blockHeight = PreviewTextureFormatInfo.GetBlockHeight(format);
                Assert.Equal(blockWidth, blockHeight);
                if (PreviewTextureFormatInfo.IsBlockCompressed(format))
                {
                    Assert.True(blockWidth is 4 or 5 or 6 or 8 or 10 or 12, $"Unexpected block width {blockWidth} for {format}.");
                }
                else
                {
                    Assert.Equal(1, blockWidth);
                }

                if (PreviewTextureFormatInfo.IsEtc2OrEac(format) || PreviewTextureFormatInfo.IsAstcLdr(format))
                {
                    Assert.True(PreviewTextureFormatInfo.IsBlockCompressed(format), $"Expected {format} to be block-compressed.");
                    Assert.Throws<ArgumentOutOfRangeException>(() => { _ = D3D11PreviewDevice.ToDxgiFormat(format); });
                    mobileCompressedCount++;
                    continue;
                }

                int dxgi = D3D11PreviewDevice.ToDxgiFormat(format);
                Assert.True(dxgi > 0, $"Invalid DXGI format {dxgi} for {format}.");
                Assert.True(dxgiCodes.Add(dxgi), $"Duplicate DXGI format {dxgi} for {format}.");
            }

            Assert.Equal(23, dxgiCodes.Count);
            Assert.Equal(13, mobileCompressedCount);
            Assert.True(PreviewTextureFormatInfo.IsBlockCompressed(PreviewTextureFormat.Bc1Unorm));
            Assert.True(PreviewTextureFormatInfo.IsBlockCompressed(PreviewTextureFormat.Bc7Unorm));
            Assert.False(PreviewTextureFormatInfo.IsBlockCompressed(PreviewTextureFormat.Rgba8Unorm));
            Assert.True(PreviewTextureFormatInfo.IsDepthFormat(PreviewTextureFormat.Depth32Float));
            Assert.True(PreviewTextureFormatInfo.IsDepthFormat(PreviewTextureFormat.Depth24Stencil8));
            Assert.False(PreviewTextureFormatInfo.IsDepthFormat(PreviewTextureFormat.R32Float));
        }

        [Fact]
        public void D3D11PreviewDevice_ThrowsPlatformNotSupportedOutsideWindows()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            Assert.False(D3D11PreviewDevice.IsSupportedOnCurrentHost());
            Assert.Throws<PlatformNotSupportedException>(() => new D3D11PreviewDevice());
        }

        [Fact]
        public void ShaderPreviewRenderer_RealUnity7FixtureShaders_OrchestratesMockDeviceAndCachesPipelines()
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
            var shaders = manager.ProjectIndex.GetHandles()
                .Where(h => h.Type == ClassIDType.Shader)
                .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
                .ToArray();
            Assert.Equal(2, shaders.Length);

            foreach (var shader in shaders)
            {
                var scene = ShaderPreviewService.Prepare(shader, null, (_, _) => throw new InvalidDataException(),
                    manager.ResolveHandle, CancellationToken.None);
                var device = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Fake OpenGL 4.6 Core");

                using (var renderer = new ShaderPreviewRenderer(scene, device))
                {
                    Assert.Equal(ShaderPreviewBackendKind.OpenGL, renderer.BackendKind);
                    Assert.Equal("Fake OpenGL 4.6 Core", renderer.BackendName);
                    Assert.Equal(0, device.ActiveScopeDepth);
                    Assert.Equal(1, device.ScopeEnterCount);

                    var frame1 = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
                    Assert.Equal(ShaderPreviewService.RenderSize, frame1.Width);
                    Assert.Equal(ShaderPreviewService.RenderSize, frame1.Height);
                    Assert.Equal(ShaderPreviewService.RenderSize * ShaderPreviewService.RenderSize * 4, frame1.RgbaPixels.Length);
                    // Renderer always forces opaque alpha on the composited preview frame.
                    Assert.Equal(255, frame1.RgbaPixels[3]);
                    Assert.Equal(255, frame1.RgbaPixels[^1]);
                    Assert.Equal(0, device.ActiveScopeDepth);
                    Assert.Equal(2, device.ScopeEnterCount);
                    Assert.NotEmpty(device.CreatedGraphicsPipelines);
                    Assert.True(device.DrawIndexedCount > 0);
                    var readCall = Assert.Single(device.ReadPixelsCalls);
                    Assert.Equal(PreviewTextureFormat.Rgba8Unorm, readCall.Format);

                    int pipelinesAfterFirstFrame = device.CreatedGraphicsPipelines.Count;
                    int bufferUpdatesBefore = device.BufferUpdateCount;

                    var frame2 = renderer.Render(ShaderPreviewCamera.Default with { Yaw = 0.75f }, CancellationToken.None);
                    Assert.Equal(pipelinesAfterFirstFrame, device.CreatedGraphicsPipelines.Count);
                    Assert.True(device.BufferUpdateCount > bufferUpdatesBefore);
                    Assert.Equal(0, device.ActiveScopeDepth);
                    Assert.Equal(3, device.ScopeEnterCount);
                }

                Assert.True(device.Disposed);
            }
        }

        [Fact]
        public void ShaderPreviewRenderer_RealUnity7MaterialAndFontGlyph_UploadsExpectedTextures()
        {
            using var manager = new AssetsManager { LazyLoading = true };
            manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
            var handles = manager.ProjectIndex.GetHandles().ToArray();

            // 1) Real Unity 7 material with embedded shader prepares and uploads textures cleanly.
            var fixtureMat = Assert.IsType<Material>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "fixture_mat")));
            var fixtureShader = ShaderPreviewService.ResolveReference(fixtureMat.m_Shader, fixtureMat.assetsFile,
                (_, _) => throw new InvalidDataException(), manager.ResolveHandle, CancellationToken.None);
            var materialScene = ShaderPreviewService.Prepare(fixtureShader, fixtureMat, (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle, CancellationToken.None);
            var materialDevice = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");
            using (var materialRenderer = new ShaderPreviewRenderer(materialScene, materialDevice))
            {
                var frame = materialRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
                Assert.Equal(ShaderPreviewService.RenderSize, frame.Width);
                Assert.True(materialDevice.DrawIndexedCount > 0);
            }

            // 2) Dynamic font sample produces PreviewTextureFormat.A8Unorm and uploads it through IShaderPreviewDevice.
            var atlas = Assert.IsType<Texture2D>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "Font Texture")));
            var fontMaterial = Assert.IsType<Material>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "Font Material")));
            var fontOwner = DynamicFontMaterialPreview.FindOwner(fontMaterial, atlas, manager.ResolveHandle, CancellationToken.None);
            var glyphSample = DynamicFontMaterialPreview.CreateSample(fontOwner);
            Assert.Equal(PreviewTextureFormat.A8Unorm, glyphSample.Format);

            byte[] vs = BuildMinimalDxbc(ShaderPreviewProgramKind.Vertex, [("POSITION", 0, 15)], [("SV_Position", 0, 15)]);
            byte[] ps = BuildTexturedPixelDxbc(textureSlot: 0, samplerSlot: 0);
            var pass = new LegacyShaderPreviewPass("GUI/Text Shader", "Pass0", "Always", [], new ShaderPreviewState(),
                new ShaderPreviewStage(vs, [], []),
                new ShaderPreviewStage(ps, [], [new ShaderPreviewTextureBinding("_MainTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)]));
            var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);
            var glyphScene = new ShaderPreviewScene(
                "GUI/Text Shader",
                ShaderPreviewGeometry.Plane,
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

            var fontDevice = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");
            using (var fontRenderer = new ShaderPreviewRenderer(glyphScene, fontDevice))
            {
                var frame = fontRenderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
                Assert.Equal(ShaderPreviewService.RenderSize, frame.Width);
                Assert.Contains(fontDevice.CreatedTextures, tex => tex.Format == PreviewTextureFormat.A8Unorm);
            }
        }

        [Fact]
        public void ShaderPreviewRenderer_GrabMsaaAndRenderTargetOperations_InvokeTypedDeviceCommands()
        {
            byte[] vs = BuildMinimalDxbc(ShaderPreviewProgramKind.Vertex, [("POSITION", 0, 15)], [("SV_Position", 0, 15)]);
            byte[] ps = BuildMinimalDxbc(ShaderPreviewProgramKind.Pixel, [("SV_Position", 0, 15)], [("SV_Target", 0, 15)]);

            var rtBase = new ShaderPreviewRenderTarget("BaseRT", 64) { Format = PreviewTextureFormat.Rgba16Float };
            var rtPyramid = new ShaderPreviewRenderTarget("PyramidRT", 64, Filter: 2) { Format = PreviewTextureFormat.Rgba16Float, MipLevels = 2 };
            var state = new ShaderPreviewState { AlphaToMask = true };
            var pass = new LegacyShaderPreviewPass("Test/MultiOp", "Pass0", "Always", [], state,
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []));
            var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);

            var scene = new ShaderPreviewScene(
                "Test/MultiOp",
                ShaderPreviewGeometry.Plane,
                IsAnimated: false,
                Operations:
                [
                    new ShaderPreviewDraw(pass, light) { Output = rtBase },
                    new ShaderPreviewCopyMip(rtBase, rtPyramid, Mip: 1),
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

            var device = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");
            using var renderer = new ShaderPreviewRenderer(scene, device);
            renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

            Assert.Contains((PreviewTextureFormat.Rgba8Unorm, 4), device.RequiredMultisampling);
            Assert.Contains((PreviewTextureFormat.Depth24Stencil8, 4), device.RequiredMultisampling);
            Assert.True(device.LastClearFrameShowBackgroundPattern);
            Assert.Contains(device.CopySubresourceCalls, call => call.SourceMip == 0 && call.DestinationMip == 1);
            Assert.Contains(device.CopyColorCalls, call => call.ResolveMultisample);
            Assert.Equal(2, device.CopyColorCalls.Count); // 1 GrabPass resolve + 1 final MSAA resolve
            Assert.True(device.ClearColorCalls >= 1);
        }

        [Fact]
        public void ShaderPreviewRenderer_ComputeDispatch_BindsTypedOutputsAndDispatchesGroups()
        {
            byte[] cs = BuildMinimalComputeDxbc(threadsX: 8, threadsY: 8, threadsZ: 1, uavBufferSlot: 0, uavStride: 16);
            var kernel = new ShaderPreviewComputeKernel(
                "TestCompute",
                "KMain",
                new ShaderPreviewStage(cs, [], []),
                ThreadsX: 8,
                ThreadsY: 8,
                ThreadsZ: 1,
                Outputs: [new ShaderPreviewComputeOutput("_OutBuf", Slot: 0, Dimension: null)]);
            var computeBuffer = new ShaderPreviewComputeBuffer("_OutBuf", Count: 64, Stride: 16);
            var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);

            var scene = new ShaderPreviewScene(
                "Test/Compute",
                ShaderPreviewGeometry.ScreenQuad,
                IsAnimated: false,
                Operations:
                [
                    new ShaderPreviewDispatch(kernel, Width: 20, Height: 17, Depth: 1)
                    {
                        ComputeBuffers = new Dictionary<string, ShaderPreviewComputeBuffer> { ["_OutBuf"] = computeBuffer },
                        ClearOutputs = true
                    }
                ],
                AmbientLinear: NumericsVector3.Zero,
                Lights: [light],
                Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
                Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
                UnusedMaterialKeywords: [],
                LightingPass: BuiltInLightingPass.None,
                ImageEffect: null,
                CameraTextures: new HashSet<string>(StringComparer.Ordinal));

            var device = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");
            using var renderer = new ShaderPreviewRenderer(scene, device);
            renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

            Assert.Single(device.CreatedComputePipelines);
            Assert.Single(device.CreatedComputeBuffers);
            Assert.Equal((64, 16), device.CreatedComputeBuffers[0]);
            Assert.Equal(1, device.ClearComputeBufferCount);
            Assert.Single(device.DispatchCalls);
            Assert.Equal((3u, 3u, 1u), device.DispatchCalls[0]);
        }

        [Fact]
        public void ShaderPreviewRenderer_DepthBlitPass_UsesDepthOnlyPrePassAndReadsDepth32Float()
        {
            byte[] vs = BuildMinimalDxbc(ShaderPreviewProgramKind.Vertex, [("POSITION", 0, 15)], [("SV_Position", 0, 15)]);
            byte[] ps = BuildMinimalDxbc(ShaderPreviewProgramKind.Pixel, [("SV_Position", 0, 15)], [("SV_Depth", 0, 1)]);
            var pass = new LegacyShaderPreviewPass("Hidden/BlitToDepth_MSAA", "Pass0", "Always", [],
                new ShaderPreviewState { ZWrite = true, ZTest = ShaderPreviewDepth.Always },
                new ShaderPreviewStage(vs, [], []), new ShaderPreviewStage(ps, [], []));
            var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);

            var scene = new ShaderPreviewScene(
                "Hidden/BlitToDepth_MSAA",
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
                CameraTextures: new HashSet<string>(StringComparer.Ordinal))
            {
                DepthBlitSamples = 4
            };

            var device = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");
            using var renderer = new ShaderPreviewRenderer(scene, device);
            var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);

            Assert.Contains((PreviewTextureFormat.Depth32Float, 4), device.RequiredMultisampling);
            Assert.Contains(device.CreatedGraphicsPipelines, p => p.DepthOnly && p.Fragment == null);
            Assert.Contains(device.CreatedGraphicsPipelines, p => !p.DepthOnly && p.IsDepthBlit && p.DepthBlitSamples == 4);
            Assert.Single(device.ReadPixelsCalls);
            Assert.Equal(PreviewTextureFormat.Depth32Float, device.ReadPixelsCalls[0].Format);
            Assert.Equal(255, frame.RgbaPixels[3]);
        }

        [Fact]
        public void ShaderPreviewRenderer_DisposesDeviceCleanlyAndExitsScopeOnInitFailure()
        {
            var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);
            var scene = new ShaderPreviewScene(
                "Test/FailInit",
                ShaderPreviewGeometry.Sphere,
                IsAnimated: false,
                Operations: [],
                AmbientLinear: NumericsVector3.Zero,
                Lights: [light],
                Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
                Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
                UnusedMaterialKeywords: [],
                LightingPass: BuiltInLightingPass.None,
                ImageEffect: null,
                CameraTextures: new HashSet<string>(StringComparer.Ordinal));

            var failingDevice = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Failing") { FailOnCreateTexture = true };
            Assert.Throws<InvalidOperationException>(() => new ShaderPreviewRenderer(scene, failingDevice));
            Assert.Equal(0, failingDevice.ActiveScopeDepth);
            Assert.True(failingDevice.Disposed);

            var okDevice = new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "OK");
            var renderer = new ShaderPreviewRenderer(scene, okDevice);
            renderer.Dispose();
            renderer.Dispose(); // idempotent
            Assert.True(okDevice.Disposed);
            Assert.Throws<ObjectDisposedException>(() => renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None));
        }

        [Fact]
        public void ShaderPreviewRendererFactory_SelectsByOsOverrideAndCachesProbes()
        {
            int d3dProbeCount = 0;
            int glProbeCount = 0;
            var d3d = new ShaderPreviewBackendRegistration(
                ShaderPreviewBackendKind.Direct3D11, "Direct3D 11",
                () => { d3dProbeCount++; return ShaderPreviewBackendSupport.HardwarePresentation; },
                () => new RecordingPreviewDevice(ShaderPreviewBackendKind.Direct3D11, "Direct3D 11"));
            var gl = new ShaderPreviewBackendRegistration(
                ShaderPreviewBackendKind.OpenGL, "OpenGL 4.6 Core",
                () => { glProbeCount++; return ShaderPreviewBackendSupport.HardwarePresentation; },
                () => new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "OpenGL 4.6 Core"));
            int vulkanProbeCount = 0;
            var vulkan = new ShaderPreviewBackendRegistration(
                ShaderPreviewBackendKind.Vulkan, "Vulkan",
                () => { vulkanProbeCount++; return ShaderPreviewBackendSupport.HardwarePresentation; },
                () => new RecordingPreviewDevice(ShaderPreviewBackendKind.Vulkan, "Vulkan"));

            // Windows prefers D3D11
            var winFactory = new ShaderPreviewRendererFactory(() => [gl, vulkan, d3d], () => null, () => true);
            Assert.True(winFactory.IsAvailable);
            Assert.Equal(ShaderPreviewBackendKind.Direct3D11, winFactory.PreferredBackend);
            Assert.Equal("Direct3D 11", winFactory.PreferredBackendName);
            Assert.Equal(1, d3dProbeCount);
            Assert.Equal(0, vulkanProbeCount);
            Assert.Equal(0, glProbeCount);

            // Windows respects explicit ASSETSTUDIO_SHADER_BACKEND=opengl override
            string? overrideValue = "opengl";
            var overrideFactory = new ShaderPreviewRendererFactory(() => [d3d, vulkan, gl], () => overrideValue, () => true);
            Assert.Equal(ShaderPreviewBackendKind.OpenGL, overrideFactory.PreferredBackend);
            Assert.Equal("OpenGL 4.6 Core", overrideFactory.PreferredBackendName);
            overrideValue = "invalid-backend";
            Assert.False(overrideFactory.IsAvailable);
            Assert.Null(overrideFactory.PreferredBackend);

            var linuxFactory = new ShaderPreviewRendererFactory(() => [gl, d3d, vulkan], () => null, () => false);
            Assert.True(linuxFactory.IsAvailable);
            Assert.Equal(ShaderPreviewBackendKind.Vulkan, linuxFactory.PreferredBackend);
            Assert.Equal(1, d3dProbeCount);
            Assert.Equal(1, vulkanProbeCount);
            Assert.Equal(1, glProbeCount);

            // No backend available throws PlatformNotSupportedException on Create
            var emptyFactory = new ShaderPreviewRendererFactory(() => [], () => null, () => false);
            Assert.False(emptyFactory.IsAvailable);
            Assert.Null(emptyFactory.PreferredBackend);
            var dummyScene = new ShaderPreviewScene("Dummy", ShaderPreviewGeometry.Sphere, false, [], NumericsVector3.Zero,
                [new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One)],
                new Dictionary<string, NumericsVector4>(), new Dictionary<string, ShaderPreviewTexture>(), [],
                BuiltInLightingPass.None, null, new HashSet<string>());
            Assert.Throws<PlatformNotSupportedException>(() => emptyFactory.Create(dummyScene));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ShaderPreviewRendererFactory_OnlySelectsOpenGlAfterCheckingHardwarePresentation(bool windows)
        {
            var probes = new List<ShaderPreviewBackendKind>();
            ShaderPreviewBackendRegistration Register(ShaderPreviewBackendKind kind, ShaderPreviewBackendSupport support) =>
                new(kind, kind.ToString(), () => { probes.Add(kind); return support; },
                    () => new RecordingPreviewDevice(kind, kind.ToString()));

            var dx11 = Register(ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendSupport.Unavailable);
            var gl = Register(ShaderPreviewBackendKind.OpenGL, ShaderPreviewBackendSupport.HardwarePresentation);
            var primary = Register(windows ? ShaderPreviewBackendKind.Direct3D12 : ShaderPreviewBackendKind.Metal,
                ShaderPreviewBackendSupport.HardwarePresentation);
            var vulkan = Register(ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendSupport.HardwarePresentation);
            var factory = new ShaderPreviewRendererFactory(() => [gl, primary, dx11, vulkan], () => null, () => windows);
            Assert.Equal(ShaderPreviewBackendKind.Vulkan, factory.PreferredBackend);
            Assert.DoesNotContain(gl.Kind, probes);
            Assert.DoesNotContain(primary.Kind, probes);

            foreach (var support in new[] { ShaderPreviewBackendSupport.Software, ShaderPreviewBackendSupport.OffscreenOnly, ShaderPreviewBackendSupport.Unavailable })
            {
                probes.Clear();
                var limited = Register(ShaderPreviewBackendKind.Vulkan, support);
                factory = new ShaderPreviewRendererFactory(() => [gl, limited, primary, dx11], () => null, () => windows);
                Assert.Equal(primary.Kind, factory.PreferredBackend);
                Assert.DoesNotContain(gl.Kind, probes);

                probes.Clear();
                var missing = Register(primary.Kind, ShaderPreviewBackendSupport.Unavailable);
                factory = new ShaderPreviewRendererFactory(() => [gl, limited, missing, dx11], () => null, () => windows);
                Assert.Equal(gl.Kind, factory.PreferredBackend);
                using var device = factory.CreateDevice();
                Assert.Equal(gl.Kind, device.BackendKind);
                ShaderPreviewBackendKind[] expected = windows
                    ? [dx11.Kind, limited.Kind, missing.Kind, gl.Kind]
                    : [limited.Kind, missing.Kind, gl.Kind];
                Assert.Equal(expected, probes);
            }
        }

        [Fact]
        public void ShaderPreviewRendererFactory_RequiresExplicitSoftwareAndPreservesCreationErrors()
        {
            string? requested = null;
            var vulkan = new ShaderPreviewBackendRegistration(
                ShaderPreviewBackendKind.Vulkan, "Vulkan", () => ShaderPreviewBackendSupport.Software,
                () => new RecordingPreviewDevice(ShaderPreviewBackendKind.Vulkan, "Vulkan"));
            var gl = new ShaderPreviewBackendRegistration(
                ShaderPreviewBackendKind.OpenGL, "OpenGL", () => ShaderPreviewBackendSupport.Unavailable,
                () => new RecordingPreviewDevice(ShaderPreviewBackendKind.OpenGL, "OpenGL"));
            var factory = new ShaderPreviewRendererFactory(() => [gl, vulkan], () => requested, () => false);
            Assert.False(factory.IsAvailable);
            requested = "vulkan";
            using var device = factory.CreateDevice();
            Assert.Equal(vulkan.Kind, device.BackendKind);
            requested = "opengl";
            gl = gl with { Probe = () => ShaderPreviewBackendSupport.Software };
            factory = new ShaderPreviewRendererFactory(() => [gl, vulkan], () => requested, () => false);
            Assert.Equal(gl.Kind, factory.PreferredBackend);
            requested = null;
            gl = gl with { Probe = () => ShaderPreviewBackendSupport.HardwarePresentation };
            vulkan = vulkan with
            {
                Probe = () => ShaderPreviewBackendSupport.HardwarePresentation,
                CreateDevice = () => throw new InvalidOperationException("Vulkan initialization failed.")
            };
            factory = new ShaderPreviewRendererFactory(() => [gl, vulkan], () => requested, () => false);
            Assert.False(factory.TryCreateDevice(out var failed, out string? reason));
            Assert.Null(failed);
            Assert.Equal("Vulkan initialization failed.", reason);

            requested = "vulkan";
            vulkan = vulkan with { Probe = () => ShaderPreviewBackendSupport.Unavailable };
            factory = new ShaderPreviewRendererFactory(() => [gl, vulkan], () => requested, () => false);
            Assert.False(factory.IsAvailable);
            Assert.Null(factory.PreferredBackend);
        }

        [Fact]
        public async Task ShaderPreviewViewModel_UsesInjectedFactoryExposesBackendAndDisposesCleanly()
        {
            var fakeRenderer = new FakeRenderer(ShaderPreviewBackendKind.OpenGL, "OpenGL 4.6 Core (EGL)");
            var fakeFactory = new FakeRendererFactory(fakeRenderer);
            var statusReady = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondFrameReady = new TaskCompletionSource<ShaderPreviewFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int frameUpdates = 0;

            using var vm = new ShaderPreviewViewModel(action => action(), fakeFactory);
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ShaderPreviewViewModel.Status) && vm.Status != null)
                {
                    statusReady.TrySetResult(vm.Status);
                }
                if (args.PropertyName == nameof(ShaderPreviewViewModel.Frame) && vm.Frame != null)
                {
                    if (Interlocked.Increment(ref frameUpdates) == 2)
                    {
                        secondFrameReady.TrySetResult(vm.Frame);
                    }
                }
            };

            var dummyScene = new ShaderPreviewScene("Standard", ShaderPreviewGeometry.Sphere, false, [], NumericsVector3.Zero,
                [new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One)],
                new Dictionary<string, NumericsVector4>(), new Dictionary<string, ShaderPreviewTexture>(), [],
                BuiltInLightingPass.None, null, new HashSet<string>());

            vm.Open(_ => dummyScene);
            Assert.Equal("Standard", await statusReady.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(ShaderPreviewBackendKind.OpenGL, vm.BackendKind);
            Assert.Equal("OpenGL 4.6 Core (EGL)", vm.BackendName);
            Assert.NotNull(vm.Frame);
            Assert.Equal(1, fakeFactory.CreateCount);
            Assert.Equal(1, fakeRenderer.RenderCount);

            vm.UpdateCamera(ShaderPreviewCamera.Default with { Yaw = 1.0f });
            Assert.NotNull(await secondFrameReady.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, fakeFactory.CreateCount);
            Assert.Equal(2, fakeRenderer.RenderCount);

            vm.Clear();
            Assert.True(fakeRenderer.Disposed);
            Assert.Null(vm.BackendKind);
            Assert.Null(vm.BackendName);
            Assert.Null(vm.Frame);
        }

        [Fact]
        public void ShaderConversionClassifier_SupportsOpenGlBackendAndPreservesLegacyDiagnostics()
        {
            var openGlDiag = ShaderConversionClassifier.ClassifyPreview(
                "Standard", new[] { 2020, 3, 40 }, isWindows: false, d3d11Rendered: false,
                hasPreviewTexture: false, isMaterialPreview: true,
                hasNativeShaderBackend: true, renderedBackendName: "OpenGL 4.6 Core (EGL)", renderedWithOpenGl: true);
            Assert.Equal(ShaderPreviewRenderMode.InterpretedOpenGlShader, openGlDiag.RenderMode);
            Assert.Equal("OpenGL Shader", openGlDiag.BadgeLabel);
            Assert.Contains("OpenGL 4.6 Core (EGL)", openGlDiag.Reason, StringComparison.Ordinal);

            var versionFallback = ShaderConversionClassifier.ClassifyPreview(
                "Universal Render Pipeline/Lit", new[] { 6000, 3, 18 }, isWindows: false, d3d11Rendered: false,
                hasPreviewTexture: true, isMaterialPreview: true,
                hasNativeShaderBackend: true);
            Assert.Equal(ShaderPreviewRenderMode.MaterialPbrApproximation, versionFallback.RenderMode);
            Assert.DoesNotContain("only available on Windows", versionFallback.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("6000.3.18", versionFallback.Reason, StringComparison.Ordinal);

            var noBackend = ShaderConversionClassifier.ClassifyPreview(
                "Standard", new[] { 2020, 3, 40 }, isWindows: false, d3d11Rendered: false,
                hasPreviewTexture: false, isMaterialPreview: false,
                hasNativeShaderBackend: false);
            Assert.Equal(ShaderPreviewRenderMode.ShaderLabText, noBackend.RenderMode);
            Assert.Contains("No native shader preview backend", noBackend.Reason, StringComparison.Ordinal);

            // Backward compatibility: legacy calls without hasNativeShaderBackend preserve original wording.
            var legacy = ShaderConversionClassifier.ClassifyPreview(
                "Standard", new[] { 2020, 3, 40 }, isWindows: false, d3d11Rendered: false,
                hasPreviewTexture: false, isMaterialPreview: false);
            Assert.Contains("Windows", legacy.Reason, StringComparison.OrdinalIgnoreCase);
        }

        private static byte[] BuildMinimalDxbc(
            ShaderPreviewProgramKind kind,
            (string Semantic, uint Index, byte Mask)[] inputs,
            (string Semantic, uint Index, byte Mask)[] outputs)
        {
            byte[] isgn = BuildSignatureChunk(inputs);
            byte[] osgn = BuildSignatureChunk(outputs);
            uint versionToken = ((uint)kind << 16) | 0x0040u; // SM 4.0
            uint[] words = [versionToken, 3u, (1u << 24) | 62u /* ret */];
            byte[] shdr = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(i * 4), words[i]);
            }
            return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", shdr)]);
        }

        private static byte[] BuildTexturedPixelDxbc(uint textureSlot, uint samplerSlot)
        {
            byte[] isgn = BuildSignatureChunk([("SV_Position", 0, 15)]);
            byte[] osgn = BuildSignatureChunk([("SV_Target", 0, 15)]);
            uint versionToken = ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u; // ps_4_0
            // dcl_resource_texture2d (float,float,float,float) t0: opcode 88, dim 3 (Texture2D) in bits 11..15, length 4
            uint dclResource = (4u << 24) | (3u << 11) | 88u;
            uint texOperand = (1u << 20) | (7u << 12); // 1D immediate resource operand
            // dcl_sampler s0, mode_default: opcode 90, flags 0, length 3
            uint dclSampler = (3u << 24) | 90u;
            uint samplerOperand = (1u << 20) | (6u << 12); // 1D immediate sampler operand
            uint ret = (1u << 24) | 62u;
            uint[] words =
            [
                versionToken, 10u,
                dclResource, texOperand, textureSlot, 0x5555u,
                dclSampler, samplerOperand, samplerSlot,
                ret
            ];
            byte[] shdr = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(i * 4), words[i]);
            }
            return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", shdr)]);
        }

        private static byte[] BuildMinimalComputeDxbc(uint threadsX, uint threadsY, uint threadsZ, uint uavBufferSlot, uint uavStride)
        {
            uint versionToken = ((uint)ShaderPreviewProgramKind.Compute << 16) | 0x0050u; // cs_5_0
            uint dclThreadGroup = (4u << 24) | 155u;
            uint dclUavStructured = (4u << 24) | 158u;
            uint uavOperand = (1u << 20) | (30u << 12); // 1D immediate UAV operand
            uint ret = (1u << 24) | 62u;
            uint[] words =
            [
                versionToken, 11u,
                dclThreadGroup, threadsX, threadsY, threadsZ,
                dclUavStructured, uavOperand, uavBufferSlot, uavStride,
                ret
            ];
            byte[] shex = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(i * 4), words[i]);
            }
            return PackDxbc([("SHEX", shex)]);
        }

        private static byte[] BuildSignatureChunk((string Semantic, uint Index, byte Mask)[] entries)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write((uint)entries.Length);
            bw.Write(8u); // header size
            int stringBase = 8 + entries.Length * 24;
            var strings = new List<byte>();
            var offsets = new uint[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                offsets[i] = (uint)(stringBase + strings.Count);
                strings.AddRange(Encoding.ASCII.GetBytes(entries[i].Semantic));
                strings.Add(0);
            }
            for (int i = 0; i < entries.Length; i++)
            {
                bw.Write(offsets[i]);
                bw.Write(entries[i].Index);
                bw.Write(0u); // system value = none
                bw.Write(3u); // component type = float
                bw.Write((uint)i); // register
                bw.Write(entries[i].Mask);
                bw.Write(entries[i].Mask); // rw mask
                bw.Write((ushort)0);
            }
            bw.Write(strings.ToArray());
            while (ms.Length % 4 != 0) bw.Write((byte)0);
            return ms.ToArray();
        }

        private static byte[] PackDxbc((string FourCc, byte[] Data)[] chunks)
        {
            int headerSize = 32 + chunks.Length * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
            var bytes = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)chunks.Length);
            int offset = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4), (uint)offset);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), (uint)chunks[i].Data.Length);
                chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
                offset += 8 + chunks[i].Data.Length;
            }
            return bytes;
        }

        private sealed class FakeRenderer(ShaderPreviewBackendKind kind, string name) : IShaderPreviewRenderer
        {
            public string BackendName => name;
            public ShaderPreviewBackendKind BackendKind => kind;
            public int RenderCount { get; private set; }
            public bool Disposed { get; private set; }

            public ShaderPreviewFrame Render(ShaderPreviewCamera camera, CancellationToken token, float time = 0,
                float deltaTime = 0, bool resetMotionHistory = false)
            {
                RenderCount++;
                return new ShaderPreviewFrame(4, 4, new byte[4 * 4 * 4]);
            }

            public void Dispose() => Disposed = true;
        }

        private sealed class FakeRendererFactory(IShaderPreviewRenderer renderer) : IShaderPreviewRendererFactory
        {
            public bool IsAvailable => true;
            public ShaderPreviewBackendKind? PreferredBackend => renderer.BackendKind;
            public string? PreferredBackendName => renderer.BackendName;
            public int CreateCount { get; private set; }

            public IShaderPreviewRenderer Create(ShaderPreviewScene scene)
            {
                CreateCount++;
                return renderer;
            }
        }

        private sealed class RecordingPreviewDevice(ShaderPreviewBackendKind kind, string name) : IShaderPreviewDevice
        {
            private int _nextId = 1;

            public string BackendName => name;
            public ShaderPreviewBackendKind BackendKind => kind;
            public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);

            public bool FailOnCreateTexture { get; init; }
            public bool Disposed { get; private set; }
            public int ActiveScopeDepth { get; private set; }
            public int ScopeEnterCount { get; private set; }
            public int BufferUpdateCount { get; private set; }
            public int DrawIndexedCount { get; private set; }
            public int ClearColorCalls { get; private set; }
            public int ClearComputeBufferCount { get; private set; }
            public bool LastClearFrameShowBackgroundPattern { get; private set; }
            public List<PreviewTextureDesc> CreatedTextures { get; } = [];
            public List<PreviewGraphicsPipelineDesc> CreatedGraphicsPipelines { get; } = [];
            public List<PreviewComputePipelineDesc> CreatedComputePipelines { get; } = [];
            public List<(int Count, int Stride)> CreatedComputeBuffers { get; } = [];
            public List<(PreviewTextureFormat Format, int Samples)> RequiredMultisampling { get; } = [];
            public List<(bool ResolveMultisample, GpuTextureHandle Src, GpuTextureHandle Dst)> CopyColorCalls { get; } = [];
            public List<(int SourceMip, int SourceSlice, int DestinationMip, int DestinationSlice)> CopySubresourceCalls { get; } = [];
            public List<(uint X, uint Y, uint Z)> DispatchCalls { get; } = [];
            public List<(int Width, int Height, PreviewTextureFormat Format)> ReadPixelsCalls { get; } = [];

            public IDisposable EnterContextScope()
            {
                ScopeEnterCount++;
                ActiveScopeDepth++;
                return new Scope(this);
            }

            public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind bufferKind, bool mutable = false, int structureStride = 0) =>
                new(_nextId++);

            public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) => BufferUpdateCount++;

            public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
            {
                CreatedComputeBuffers.Add((elementCount, elementStride));
                return new(_nextId++);
            }

            public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);

            public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
                ReadOnlySpan<PreviewTextureSubresource> subresources = default)
            {
                if (FailOnCreateTexture)
                {
                    throw new InvalidOperationException("Simulated GPU texture allocation failure.");
                }
                CreatedTextures.Add(desc);
                return new(_nextId++);
            }

            public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
            public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);

            public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
            {
                CreatedGraphicsPipelines.Add(desc);
                return new(_nextId++);
            }

            public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
            {
                CreatedComputePipelines.Add(desc);
                return new(_nextId++);
            }

            public void ClearBindings() { }
            public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern,
                float background = 0.18f, float depthValue = 1f) => LastClearFrameShowBackgroundPattern = showBackgroundPattern;
            public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) => ClearColorCalls++;
            public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
            public void ClearComputeOutput(GpuComputeBufferHandle buffer) => ClearComputeBufferCount++;
            public void ClearComputeOutput(GpuTextureHandle texture) { }
            public void SetRenderPass(PreviewRenderPassDesc pass) { }
            public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
            public void SetTopology(PreviewPrimitiveTopology topology) { }
            public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
            public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
            public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
            public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
            public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
            public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
            public void DrawIndexed(int indexCount, int startIndex = 0) => DrawIndexedCount++;
            public void DrawVertices(int vertexCount) { }
            public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
            public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => DispatchCalls.Add((groupsX, groupsY, groupsZ));

            public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) =>
                CopyColorCalls.Add((resolveMultisample, source, destination));

            public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
                GpuTextureHandle destination, int destinationMip, int destinationSlice) =>
                CopySubresourceCalls.Add((sourceMip, sourceSlice, destinationMip, destinationSlice));

            public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) =>
                RequiredMultisampling.Add((format, sampleCount));

            public void RequireVertexRenderTargetArrayIndex() { }

            public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
            {
                ReadPixelsCalls.Add((width, height, format));
                return new byte[width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format)];
            }

            public void Dispose() => Disposed = true;

            private sealed class Scope(RecordingPreviewDevice owner) : IDisposable
            {
                private bool _exited;
                public void Dispose()
                {
                    if (!_exited)
                    {
                        _exited = true;
                        owner.ActiveScopeDepth--;
                    }
                }
            }
        }
    }
}
