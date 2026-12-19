#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class RhiShadowAndAngleInteropTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private const string FullscreenTriVsHlsl = """
        struct VsOut
        {
            float4 Pos : SV_Position;
            float2 Uv  : TEXCOORD0;
        };

        VsOut main(uint vid : SV_VertexID)
        {
            VsOut o;
            float2 uv = float2((vid << 1) & 2, vid & 2);
            o.Pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
            o.Uv = uv;
            return o;
        }
        """;

    private const string ShadowSamplePsHlsl = """
        Texture2D<float> gShadowMap : register(t0);
        SamplerComparisonState gShadowSampler : register(s0);

        cbuffer ShadowTestParams : register(b0)
        {
            float4 uParams; // x = compareRefZ, y = uvOffsetX, z = uvOffsetY, w = unused
        };

        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
        {
            float2 sampleUv = uv + uParams.yz;
            float lit = gShadowMap.SampleCmpLevelZero(gShadowSampler, sampleUv, uParams.x);
            return float4(lit, lit, lit, 1.0);
        }
        """;

    private const string SolidColorPsHlsl = """
        cbuffer SolidParams : register(b0)
        {
            float4 uColor;
        };

        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
        {
            return uColor;
        }
        """;

    private const string SampleUvPsHlsl = """
        Texture2D gTex : register(t0);
        SamplerState gSamp : register(s0);

        cbuffer SampleUvParams : register(b0)
        {
            float4 uUv;
        };

        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
        {
            return gTex.SampleLevel(gSamp, uUv.xy, uUv.z);
        }
        """;

    [Fact]
    public void D3D11_ComparisonSampler_GEqualVsLEqualAndBorderZero_MatchesReversedZSemantics()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        byte[] vsBytecode = CompileHlsl(FullscreenTriVsHlsl, "main", "vs_4_0");
        byte[] psBytecode = CompileHlsl(ShadowSamplePsHlsl, "main", "ps_4_0");

        using var device = new D3D11PreviewDevice();
        using var scope = device.EnterContextScope();

        const int shadowSize = 16;
        const int targetSize = 16;

        GpuTextureHandle shadowMap = device.CreateTexture(new PreviewTextureDesc(
            shadowSize, shadowSize, PreviewTextureFormat.Depth32Float,
            PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
            IncludeStencil: false));

        GpuTextureHandle colorTarget = device.CreateTexture(new PreviewTextureDesc(
            targetSize, targetSize, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

        GpuBufferHandle cb = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);

        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false
        };
        GpuGraphicsPipelineHandle pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsBytecode, [], []),
            Fragment: new ShaderPreviewStage(psBytecode, [], []),
            State: state,
            VertexAttributes: [],
            VertexStride: 0));

        GpuSamplerHandle gEqualClamp = device.CreateSampler(new PreviewSamplerDesc(
            FilterMode: 1, WrapMode: 1, Comparison: true,
            ComparisonFunc: ShaderPreviewDepth.GEqual, BorderZero: false));
        GpuSamplerHandle lEqualClamp = device.CreateSampler(new PreviewSamplerDesc(
            FilterMode: 1, WrapMode: 1, Comparison: true,
            ComparisonFunc: ShaderPreviewDepth.LEqual, BorderZero: false));
        GpuSamplerHandle gEqualBorderZero = device.CreateSampler(new PreviewSamplerDesc(
            FilterMode: 1, WrapMode: 1, Comparison: true,
            ComparisonFunc: ShaderPreviewDepth.GEqual, BorderZero: true));

        byte SampleShadowResult(GpuSamplerHandle sampler, float compareRefZ, float uvOffsetX, float uvOffsetY)
        {
            Span<float> paramData = stackalloc float[] { compareRefZ, uvOffsetX, uvOffsetY, 0f };
            device.UpdateBuffer(cb, MemoryMarshal.AsBytes(paramData));
            device.ClearColor(colorTarget, new NumericsVector4(0.5f, 0.5f, 0.5f, 1f));
            device.SetRenderPass(new PreviewRenderPassDesc(
                colorTarget, default, pipeline, 0, 0, targetSize, targetSize));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, shadowMap);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            device.DrawVertices(3);
            device.ClearBindings();

            byte[] pixels = device.ReadPixels(colorTarget, targetSize, targetSize, PreviewTextureFormat.Rgba8Unorm);
            int centerIdx = ((targetSize / 2) * targetSize + (targetSize / 2)) * 4;
            return pixels[centerIdx];
        }

        // 1) Shadow map filled with 0.5 depth:
        //    Under Reversed-Z (GEqual): ref=0.75 (closer) -> lit (255), ref=0.25 (farther) -> shadowed (0).
        //    Under standard Z (LEqual): ref=0.75 -> shadowed (0), ref=0.25 -> lit (255).
        device.ClearDepth(shadowMap, 0.5f);

        byte gEqualCloser = SampleShadowResult(gEqualClamp, compareRefZ: 0.75f, 0f, 0f);
        byte gEqualFarther = SampleShadowResult(gEqualClamp, compareRefZ: 0.25f, 0f, 0f);
        byte lEqualCloser = SampleShadowResult(lEqualClamp, compareRefZ: 0.75f, 0f, 0f);
        byte lEqualFarther = SampleShadowResult(lEqualClamp, compareRefZ: 0.25f, 0f, 0f);

        Assert.Equal(255, gEqualCloser);
        Assert.Equal(0, gEqualFarther);
        Assert.Equal(0, lEqualCloser);
        Assert.Equal(255, lEqualFarther);

        // 2) BorderZero under Reversed-Z (GEqual):
        //    Fill shadow map with blocker depth 0.9. Sample far outside [0, 1] with ref=0.5.
        //    With BorderZero=true, border depth is 0.0 -> 0.5 >= 0.0 -> lit (255).
        //    With BorderZero=false (Clamp), clamped edge depth is 0.9 -> 0.5 >= 0.9 -> shadowed (0).
        device.ClearDepth(shadowMap, 0.9f);

        byte outOfBoundsBorderZero = SampleShadowResult(gEqualBorderZero, compareRefZ: 0.5f, uvOffsetX: 2.0f, uvOffsetY: 2.0f);
        byte outOfBoundsClamped = SampleShadowResult(gEqualClamp, compareRefZ: 0.5f, uvOffsetX: 2.0f, uvOffsetY: 2.0f);
        byte outOfBoundsNegBorderZero = SampleShadowResult(gEqualBorderZero, compareRefZ: 0.5f, uvOffsetX: -2.0f, uvOffsetY: -2.0f);

        Assert.Equal(255, outOfBoundsBorderZero);
        Assert.Equal(255, outOfBoundsNegBorderZero);
        Assert.Equal(0, outOfBoundsClamped);

        device.DestroySampler(gEqualBorderZero);
        device.DestroySampler(lEqualClamp);
        device.DestroySampler(gEqualClamp);
        device.DestroyBuffer(cb);
        device.DestroyTexture(colorTarget);
        device.DestroyTexture(shadowMap);
    }

    [Fact]
    public void D3D11_AdapterLuidSelectionAndSharedBgraKeyedMutex_WorksEndToEnd()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var defaultDevice = new D3D11PreviewDevice();
        Assert.NotEqual(0L, defaultDevice.AdapterLuid);
        _output.WriteLine($"Default D3D11 adapter LUID: 0x{defaultDevice.AdapterLuid:X16}");

        // Selecting by exact adapter LUID reproduces the same adapter.
        using var matchedDevice = new D3D11PreviewDevice(defaultDevice.AdapterLuid);
        Assert.Equal(defaultDevice.AdapterLuid, matchedDevice.AdapterLuid);

        // Selecting an unknown LUID falls back cleanly to the default hardware adapter.
        using var fallbackDevice = new D3D11PreviewDevice(preferredAdapterLuid: long.MaxValue - 987654321L);
        Assert.NotEqual(0L, fallbackDevice.AdapterLuid);

        // Shared BGRA8 keyed-mutex present target lifecycle.
        const int size = 32;
        GpuTextureHandle sharedTex = matchedDevice.CreateTexture(new PreviewTextureDesc(
            size, size, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
            SharedKeyedMutex: true,
            BgraOrder: true));

        nint shareHandle = matchedDevice.GetTextureSharedHandle(sharedTex);
        Assert.NotEqual(0, shareHandle);

        Assert.True(matchedDevice.AcquireSharedTexture(sharedTex, timeoutMs: 100));
        matchedDevice.ClearColor(sharedTex, new NumericsVector4(0.25f, 0.5f, 0.75f, 1.0f));
        matchedDevice.ReleaseSharedTexture(sharedTex);
        matchedDevice.Flush();

        // Re-acquire and verify BGRA channel ordering in the DXGI_FORMAT_B8G8R8A8_UNORM texture.
        Assert.True(matchedDevice.AcquireSharedTexture(sharedTex, timeoutMs: 100));
        byte[] bgra = matchedDevice.ReadPixels(sharedTex, size, size, PreviewTextureFormat.Bgra8Unorm);
        matchedDevice.ReleaseSharedTexture(sharedTex);

        Assert.Equal(size * size * 4, bgra.Length);
        int center = ((size / 2) * size + (size / 2)) * 4;
        // Expected BGRA for (R=0.25, G=0.50, B=0.75, A=1.0): B≈191, G≈128, R≈64, A=255
        Assert.InRange(bgra[center + 0], 188, 194); // B
        Assert.InRange(bgra[center + 1], 125, 131); // G
        Assert.InRange(bgra[center + 2], 61, 67);   // R
        Assert.Equal(255, bgra[center + 3]);        // A

        matchedDevice.DestroyTexture(sharedTex);
        Assert.Equal(0, matchedDevice.GetTextureSharedHandle(sharedTex));
    }

    [Fact]
    public void D3D11_CubeFaceAndMipRenderTargets_RenderDistinctFacesAndMipsWithoutCrossContamination()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        byte[] vsBytecode = CompileHlsl(FullscreenTriVsHlsl, "main", "vs_4_0");
        byte[] psBytecode = CompileHlsl(SolidColorPsHlsl, "main", "ps_4_0");

        using var device = new D3D11PreviewDevice();
        using var scope = device.EnterContextScope();

        const int baseSize = 32;
        const int mipLevels = 4; // 32, 16, 8, 4

        GpuTextureHandle cube = device.CreateTexture(new PreviewTextureDesc(
            baseSize, baseSize, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.Cube,
            MipLevels: mipLevels,
            ArraySize: 6));

        GpuBufferHandle cb = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
        GpuGraphicsPipelineHandle pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsBytecode, [], []),
            Fragment: new ShaderPreviewStage(psBytecode, [], []),
            State: new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false
            },
            VertexAttributes: [],
            VertexStride: 0));

        // Render distinct HDR colors to every (face, mip) combination.
        static NumericsVector4 ExpectedColor(int face, int mip) =>
            new(face + 0.5f, mip + 0.25f, (face * 4 + mip) * 0.125f, 1.0f);

        Span<float> colorBytes = stackalloc float[4];
        for (int face = 0; face < 6; face++)
        {
            for (int mip = 0; mip < mipLevels; mip++)
            {
                int mipSize = Math.Max(1, baseSize >> mip);
                NumericsVector4 color = ExpectedColor(face, mip);
                colorBytes[0] = color.X;
                colorBytes[1] = color.Y;
                colorBytes[2] = color.Z;
                colorBytes[3] = color.W;
                device.UpdateBuffer(cb, MemoryMarshal.AsBytes(colorBytes));

                device.SetRenderPass(new PreviewRenderPassDesc(
                    cube, default, pipeline, 0, 0, mipSize, mipSize,
                    RenderTargetArraySlice: face,
                    RenderTargetMipSlice: mip));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
                device.DrawVertices(3);
            }
        }
        device.ClearBindings();

        // Read back every (face, mip) subresource via CopySubresource -> 2D Rgba16Float target and validate exact values.
        for (int mip = 0; mip < mipLevels; mip++)
        {
            int mipSize = Math.Max(1, baseSize >> mip);
            GpuTextureHandle readTarget = device.CreateTexture(new PreviewTextureDesc(
                mipSize, mipSize, PreviewTextureFormat.Rgba16Float,
                PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource));

            try
            {
                for (int face = 0; face < 6; face++)
                {
                    device.CopySubresource(cube, mip, face, readTarget, 0, 0);
                    byte[] raw = device.ReadPixels(readTarget, mipSize, mipSize, PreviewTextureFormat.Rgba16Float);
                    ReadOnlySpan<Half> halves = MemoryMarshal.Cast<byte, Half>(raw);

                    int px = ((mipSize / 2) * mipSize + (mipSize / 2)) * 4;
                    NumericsVector4 expected = ExpectedColor(face, mip);
                    Assert.InRange((float)halves[px + 0], expected.X - 0.02f, expected.X + 0.02f);
                    Assert.InRange((float)halves[px + 1], expected.Y - 0.02f, expected.Y + 0.02f);
                    Assert.InRange((float)halves[px + 2], expected.Z - 0.02f, expected.Z + 0.02f);
                    Assert.InRange((float)halves[px + 3], 0.99f, 1.01f);
                }
            }
            finally
            {
                device.DestroyTexture(readTarget);
            }
        }

        device.DestroyBuffer(cb);
        device.DestroyTexture(cube);
    }

    [Fact]
    public void D3D11AngleInterop_SafeNoOpWithoutCurrentContextAndPureServiceHygiene()
    {
        // Verify zero Avalonia imports in D3D11AngleInterop.cs.
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string interopPath = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "D3D11AngleInterop.cs");
        Assert.True(File.Exists(interopPath));
        string source = File.ReadAllText(interopPath);
        Assert.DoesNotContain("using Avalonia", source, StringComparison.Ordinal);

        // Verify exact extension token matching.
        Assert.True(D3D11AngleInterop.HasExtension("EGL_EXT_device_query EGL_ANGLE_device_d3d11", "EGL_EXT_device_query"));
        Assert.True(D3D11AngleInterop.HasExtension("EGL_EXT_device_query EGL_ANGLE_device_d3d11", "EGL_ANGLE_device_d3d11"));
        Assert.False(D3D11AngleInterop.HasExtension("EGL_EXT_device_query_ext", "EGL_EXT_device_query"));
        Assert.False(D3D11AngleInterop.HasExtension(null, "EGL_EXT_device_query"));

        // Without an active EGL context, all operations degrade cleanly with zero crash.
        using var interop = new D3D11AngleInterop();
        Assert.False(interop.IsAvailable);
        Assert.False(interop.TryQueryAdapterLuid(out long luid));
        Assert.Equal(0L, luid);
        Assert.False(interop.TryWrapSharedTexture(12345, 64, 64, out nint surface));
        Assert.Equal(0, surface);
        Assert.False(interop.BindTexImage(12345));
        Assert.False(interop.ReleaseTexImage(12345));
        interop.DestroySurface(0);
        interop.DestroySurface(12345);
        interop.Dispose();
        interop.Dispose();

        Assert.False(D3D11AngleInterop.TryCreate(out D3D11AngleInterop? created));
        Assert.Null(created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D3D11AngleInterop_LiveAngleEglD3D11Display_MatchesAdapterLuidAndWrapsSharedTexture(bool bgraOrder)
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        if (!TryLoadAngleDll(out nint angleLib))
        {
            _output.WriteLine("Skipping live ANGLE test: av_libglesv2.dll not found on host.");
            return;
        }

        var getPlatformDisplay = TryGetDelegate<EglGetPlatformDisplayExtProc>(angleLib, "EGL_GetPlatformDisplayEXT");
        var initialize = TryGetDelegate<EglInitializeProc>(angleLib, "EGL_Initialize");
        var terminate = TryGetDelegate<EglTerminateProc>(angleLib, "EGL_Terminate");
        var chooseConfig = TryGetDelegate<EglChooseConfigProc>(angleLib, "EGL_ChooseConfig");
        var createContext = TryGetDelegate<EglCreateContextProc>(angleLib, "EGL_CreateContext");
        var destroyContext = TryGetDelegate<EglDestroyContextProc>(angleLib, "EGL_DestroyContext");
        var createPbuffer = TryGetDelegate<EglCreatePbufferSurfaceProc>(angleLib, "EGL_CreatePbufferSurface");
        var destroySurface = TryGetDelegate<EglDestroySurfaceProc>(angleLib, "EGL_DestroySurface");
        var makeCurrent = TryGetDelegate<EglMakeCurrentProc>(angleLib, "EGL_MakeCurrent");
        var glGenTextures = TryGetDelegate<GlGenTexturesProc>(angleLib, "glGenTextures");
        var glDeleteTextures = TryGetDelegate<GlDeleteTexturesProc>(angleLib, "glDeleteTextures");
        var glBindTexture = TryGetDelegate<GlBindTextureProc>(angleLib, "glBindTexture");
        var glGenFramebuffers = TryGetDelegate<GlGenFramebuffersProc>(angleLib, "glGenFramebuffers");
        var glDeleteFramebuffers = TryGetDelegate<GlDeleteFramebuffersProc>(angleLib, "glDeleteFramebuffers");
        var glBindFramebuffer = TryGetDelegate<GlBindFramebufferProc>(angleLib, "glBindFramebuffer");
        var glFramebufferTexture2D = TryGetDelegate<GlFramebufferTexture2DProc>(angleLib, "glFramebufferTexture2D");
        var glCheckFramebufferStatus = TryGetDelegate<GlCheckFramebufferStatusProc>(angleLib, "glCheckFramebufferStatus");
        var glGetError = TryGetDelegate<GlGetErrorProc>(angleLib, "glGetError");
        var glReadPixels = TryGetDelegate<GlReadPixelsProc>(angleLib, "glReadPixels");
        var glTexParameteri = TryGetDelegate<GlTexParameteriProc>(angleLib, "glTexParameteri");
        var glCreateShader = TryGetDelegate<GlCreateShaderProc>(angleLib, "glCreateShader");
        var glDeleteShader = TryGetDelegate<GlDeleteShaderProc>(angleLib, "glDeleteShader");
        var glShaderSource = TryGetDelegate<GlShaderSourceProc>(angleLib, "glShaderSource");
        var glCompileShader = TryGetDelegate<GlCompileShaderProc>(angleLib, "glCompileShader");
        var glCreateProgram = TryGetDelegate<GlCreateProgramProc>(angleLib, "glCreateProgram");
        var glDeleteProgram = TryGetDelegate<GlDeleteProgramProc>(angleLib, "glDeleteProgram");
        var glAttachShader = TryGetDelegate<GlAttachShaderProc>(angleLib, "glAttachShader");
        var glLinkProgram = TryGetDelegate<GlLinkProgramProc>(angleLib, "glLinkProgram");
        var glUseProgram = TryGetDelegate<GlUseProgramProc>(angleLib, "glUseProgram");
        var glViewport = TryGetDelegate<GlViewportProc>(angleLib, "glViewport");
        var glDrawArrays = TryGetDelegate<GlDrawArraysProc>(angleLib, "glDrawArrays");
        var glClearColor = TryGetDelegate<GlClearColorProc>(angleLib, "glClearColor");
        var glClear = TryGetDelegate<GlClearProc>(angleLib, "glClear");
        var glGetShaderiv = TryGetDelegate<GlGetShaderivProc>(angleLib, "glGetShaderiv");
        var glGetProgramiv = TryGetDelegate<GlGetProgramivProc>(angleLib, "glGetProgramiv");

        if (getPlatformDisplay == null || initialize == null || terminate == null ||
            chooseConfig == null || createContext == null || destroyContext == null ||
            createPbuffer == null || destroySurface == null || makeCurrent == null ||
            glGenTextures == null || glDeleteTextures == null || glBindTexture == null ||
            glGenFramebuffers == null || glDeleteFramebuffers == null || glBindFramebuffer == null ||
            glFramebufferTexture2D == null || glCheckFramebufferStatus == null || glGetError == null ||
            glReadPixels == null || glTexParameteri == null || glCreateShader == null ||
            glDeleteShader == null || glShaderSource == null || glCompileShader == null ||
            glCreateProgram == null || glDeleteProgram == null || glAttachShader == null ||
            glLinkProgram == null || glUseProgram == null || glViewport == null || glDrawArrays == null ||
            glClearColor == null || glClear == null || glGetShaderiv == null || glGetProgramiv == null)
        {
            _output.WriteLine("Skipping live ANGLE test: required ANGLE test entry points missing.");
            return;
        }

        const uint EglPlatformAngle = 0x3202;
        const int EglPlatformAngleType = 0x3203;
        const int EglPlatformAngleTypeD3D11 = 0x3208;
        const int EglNone = 0x3038;
        const int EglRedSize = 0x3024;
        const int EglGreenSize = 0x3023;
        const int EglBlueSize = 0x3022;
        const int EglAlphaSize = 0x3021;
        const int EglSurfaceType = 0x3033;
        const int EglPbufferBit = 0x0001;
        const int EglRenderableType = 0x3040;
        const int EglOpenGlEs3Bit = 0x0040;
        const int EglContextClientVersion = 0x3098;
        const int EglWidth = 0x3057;
        const int EglHeight = 0x3056;
        const uint GlTexture2D = 0x0DE1;
        const uint GlTextureMinFilter = 0x2801;
        const uint GlTextureMagFilter = 0x2800;
        const int GlNearest = 0x2600;
        const uint GlVertexShader = 0x8B31;
        const uint GlFragmentShader = 0x8B30;
        const uint GlCompileStatus = 0x8B81;
        const uint GlLinkStatus = 0x8B82;
        const uint GlColorBufferBit = 0x4000;
        const uint GlTriangles = 0x0004;
        const uint GlRgba = 0x1908;
        const uint GlUnsignedByte = 0x1401;

        int[] displayAttribs = [EglPlatformAngleType, EglPlatformAngleTypeD3D11, EglNone];
        nint display = getPlatformDisplay(EglPlatformAngle, 0, displayAttribs);
        if (display == 0)
        {
            _output.WriteLine("Skipping live ANGLE test: EGL_GetPlatformDisplayEXT(D3D11) returned 0.");
            return;
        }

        if (initialize(display, out int major, out int minor) == 0)
        {
            _output.WriteLine("Skipping live ANGLE test: EGL_Initialize failed.");
            return;
        }

        nint context = 0;
        nint dummyPbuffer = 0;
        uint glTex = 0;
        uint glProgram = 0;
        try
        {
            int[] cfgAttribs =
            [
                EglSurfaceType, EglPbufferBit,
                EglRenderableType, EglOpenGlEs3Bit,
                EglRedSize, 8,
                EglGreenSize, 8,
                EglBlueSize, 8,
                EglAlphaSize, 8,
                EglNone
            ];
            nint[] cfgs = new nint[1];
            Assert.NotEqual(0, chooseConfig(display, cfgAttribs, cfgs, 1, out int numCfg));
            Assert.True(numCfg > 0 && cfgs[0] != 0);

            int[] pbAttribs = [EglWidth, 16, EglHeight, 16, EglNone];
            dummyPbuffer = createPbuffer(display, cfgs[0], pbAttribs);
            Assert.NotEqual(0, dummyPbuffer);

            int[] ctxAttribs = [EglContextClientVersion, 3, EglNone];
            context = createContext(display, cfgs[0], 0, ctxAttribs);
            Assert.NotEqual(0, context);
            Assert.NotEqual(0, makeCurrent(display, dummyPbuffer, dummyPbuffer, context));

            byte[] clearCheck = new byte[4];
            glClearColor(0.25f, 0.5f, 0.75f, 1.0f);
            glClear(GlColorBufferBit);
            glReadPixels(8, 8, 1, 1, GlRgba, GlUnsignedByte, clearCheck);
            _output.WriteLine($"ANGLE clear check RGBA=({clearCheck[0]}, {clearCheck[1]}, {clearCheck[2]}, {clearCheck[3]}), glErr=0x{glGetError():X4}");

            using var interop = new D3D11AngleInterop();
            Assert.True(interop.IsAvailable, $"Expected ANGLE interop to be available, reason: {interop.UnavailableReason}");
            Assert.Equal(display, interop.Display);

            Assert.True(interop.TryQueryAdapterLuid(out long angleAdapterLuid));
            Assert.NotEqual(0L, angleAdapterLuid);
            _output.WriteLine($"Live ANGLE EGL {major}.{minor} D3D11 adapter LUID: 0x{angleAdapterLuid:X16}, KeyedMutex={interop.SupportsKeyedMutex}");

            using var d3d11 = new D3D11PreviewDevice(angleAdapterLuid);
            Assert.Equal(angleAdapterLuid, d3d11.AdapterLuid);

            const int texSize = 64;
            GpuTextureHandle sharedTarget = d3d11.CreateTexture(new PreviewTextureDesc(
                texSize, texSize, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                SharedKeyedMutex: true,
                BgraOrder: bgraOrder));

            nint shareHandle = d3d11.GetTextureSharedHandle(sharedTarget);
            Assert.NotEqual(0, shareHandle);

            Assert.True(interop.TryWrapSharedTexture(shareHandle, texSize, texSize, out nint eglSurface),
                $"TryWrapSharedTexture failed with EGL error 0x{interop.LastEglError:X4}");
            Assert.NotEqual(0, eglSurface);

            uint[] textures = new uint[1];
            glGenTextures(1, textures);
            glTex = textures[0];
            Assert.NotEqual(0u, glTex);
            glBindTexture(GlTexture2D, glTex);
            glTexParameteri(GlTexture2D, GlTextureMinFilter, GlNearest);
            glTexParameteri(GlTexture2D, GlTextureMagFilter, GlNearest);

            // Compile minimal GLES 3.0 fullscreen blit shader (matches MeshPreviewControl zero-copy presentation).
            uint vs = glCreateShader(GlVertexShader);
            uint fs = glCreateShader(GlFragmentShader);
            string vsSrc = "#version 300 es\nout vec2 vUv;\nvoid main(){ vec2 p=vec2((gl_VertexID<<1)&2, gl_VertexID&2); vUv=p; gl_Position=vec4(p*2.0-1.0,0.0,1.0); }\n";
            string fsSrc = "#version 300 es\nprecision mediump float;\nuniform sampler2D uTex;\nin vec2 vUv;\nout vec4 oCol;\nvoid main(){ oCol = texture(uTex, vUv); }\n";
            glShaderSource(vs, 1, [vsSrc], null);
            glCompileShader(vs);
            glGetShaderiv(vs, GlCompileStatus, out int vsOk);
            glShaderSource(fs, 1, [fsSrc], null);
            glCompileShader(fs);
            glGetShaderiv(fs, GlCompileStatus, out int fsOk);
            glProgram = glCreateProgram();
            glAttachShader(glProgram, vs);
            glAttachShader(glProgram, fs);
            glLinkProgram(glProgram);
            glGetProgramiv(glProgram, GlLinkStatus, out int linkOk);
            _output.WriteLine($"ANGLE shader status: vs={vsOk}, fs={fsOk}, link={linkOk}");
            Assert.Equal(1, vsOk);
            Assert.Equal(1, fsOk);
            Assert.Equal(1, linkOk);
            glDeleteShader(vs);
            glDeleteShader(fs);
            glUseProgram(glProgram);
            glViewport(0, 0, 16, 16);

            byte[] readRgba = new byte[4];

            // Frame 1: D3D11 renders (0.8, 0.2, 0.4, 1.0) -> ANGLE GLES samples zero-copy texture & reads back.
            Assert.True(d3d11.AcquireSharedTexture(sharedTarget, timeoutMs: 100));
            Assert.False(interop.BindTexImage(eglSurface, out bool busy));
            Assert.True(busy);
            d3d11.ClearColor(sharedTarget, new NumericsVector4(0.8f, 0.2f, 0.4f, 1.0f));
            d3d11.ReleaseSharedTexture(sharedTarget);
            d3d11.Flush();

            glBindTexture(GlTexture2D, glTex);
            Assert.True(interop.BindTexImage(eglSurface),
                $"BindTexImage (frame 1) failed with EGL error 0x{interop.LastEglError:X4}");
            glDrawArrays(GlTriangles, 0, 3);
            glReadPixels(8, 8, 1, 1, GlRgba, GlUnsignedByte, readRgba);
            uint err1 = glGetError();
            Assert.False(d3d11.AcquireSharedTexture(sharedTarget, timeoutMs: 0));
            Assert.False(d3d11.TryAcquireKeyedMutex(sharedTarget, timeoutMs: 0, out bool timedOut));
            Assert.True(timedOut);
            Assert.True(interop.ReleaseTexImage(eglSurface),
                $"ReleaseTexImage (frame 1) failed with EGL error 0x{interop.LastEglError:X4}");
            _output.WriteLine($"ANGLE Frame 1 sampled RGBA=({readRgba[0]}, {readRgba[1]}, {readRgba[2]}, {readRgba[3]}), glErr=0x{err1:X4}");

            Assert.Equal(0u, err1);
            Assert.InRange(readRgba[0], 200, 208); // R ≈ 0.8 * 255 = 204
            Assert.InRange(readRgba[1], 48, 54);   // G ≈ 0.2 * 255 = 51
            Assert.InRange(readRgba[2], 99, 105);  // B ≈ 0.4 * 255 = 102
            Assert.Equal(255, readRgba[3]);

            // Frame 2: Re-acquire on D3D11, render a different color (0.1, 0.9, 0.3, 1.0), verify ANGLE sees updated pixels.
            Assert.True(d3d11.AcquireSharedTexture(sharedTarget, timeoutMs: 100));
            d3d11.ClearColor(sharedTarget, new NumericsVector4(0.1f, 0.9f, 0.3f, 1.0f));
            d3d11.ReleaseSharedTexture(sharedTarget);
            d3d11.Flush();

            Assert.True(interop.BindTexImage(eglSurface),
                $"BindTexImage (frame 2) failed with EGL error 0x{interop.LastEglError:X4}");
            glDrawArrays(GlTriangles, 0, 3);
            glReadPixels(8, 8, 1, 1, GlRgba, GlUnsignedByte, readRgba);
            uint err2 = glGetError();
            Assert.True(interop.ReleaseTexImage(eglSurface),
                $"ReleaseTexImage (frame 2) failed with EGL error 0x{interop.LastEglError:X4}");
            _output.WriteLine($"ANGLE Frame 2 sampled RGBA=({readRgba[0]}, {readRgba[1]}, {readRgba[2]}, {readRgba[3]}), glErr=0x{err2:X4}");

            Assert.Equal(0u, err2);
            Assert.InRange(readRgba[0], 22, 29);   // R ≈ 0.1 * 255 = 26
            Assert.InRange(readRgba[1], 226, 234); // G ≈ 0.9 * 255 = 230
            Assert.InRange(readRgba[2], 73, 80);   // B ≈ 0.3 * 255 = 77
            Assert.Equal(255, readRgba[3]);

            glBindTexture(GlTexture2D, 0);
            interop.DestroySurface(eglSurface);
            interop.DestroySurface(eglSurface); // Idempotent second call must not crash.

            d3d11.DestroyTexture(sharedTarget);
        }
        finally
        {
            if (glProgram != 0)
            {
                glDeleteProgram(glProgram);
            }
            if (glTex != 0)
            {
                glDeleteTextures(1, [glTex]);
            }
            _ = makeCurrent(display, 0, 0, 0);
            if (context != 0) _ = destroyContext(display, context);
            if (dummyPbuffer != 0) _ = destroySurface(display, dummyPbuffer);
            _ = terminate(display);
        }
    }

    [Fact]
    public void D3D11_SeparateWrapUVW_PointAnisoGuard_AndGpuGenerateMips_Work()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        byte[] vsBytecode = CompileHlsl(FullscreenTriVsHlsl, "main", "vs_4_0");
        byte[] psBytecode = CompileHlsl(SampleUvPsHlsl, "main", "ps_4_0");

        using var device = new D3D11PreviewDevice();
        using var scope = device.EnterContextScope();

        var colorTarget = device.CreateTexture(new PreviewTextureDesc(
            4, 4, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var cb = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: new ShaderPreviewStage(vsBytecode, [], []),
            Fragment: new ShaderPreviewStage(psBytecode, [], []),
            State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false },
            VertexAttributes: [],
            VertexStride: 0));

        // 1. Separate WrapU/WrapV + FilterMode=0 with Anisotropy>1 stays crisp Point (no forced ANISOTROPIC blend)
        //    2x2 texture: (0,0)=Red, (1,0)=Green, (0,1)=Blue, (1,1)=White
        byte[] quad2x2 =
        [
            255, 0, 0, 255,    0, 255, 0, 255,
            0, 0, 255, 255,    255, 255, 255, 255
        ];
        var tex2x2 = device.CreateTexture(
            new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            quad2x2,
            [new PreviewTextureSubresource(0, quad2x2.Length, 8, quad2x2.Length)]);

        // WrapU=0 (Wrap), WrapV=1 (Clamp), FilterMode=0 (Point), Anisotropy=8 (must remain Point!)
        var wrapUClampV = device.CreateSampler(new PreviewSamplerDesc(
            FilterMode: 0, WrapMode: 0, Anisotropy: 8, WrapV: 1, WrapW: 1));
        // WrapU=1 (Clamp), WrapV=0 (Wrap), FilterMode=0 (Point), Anisotropy=8
        var clampUWrapV = device.CreateSampler(new PreviewSamplerDesc(
            FilterMode: 0, WrapMode: 1, Anisotropy: 8, WrapV: 0, WrapW: 1));

        byte[] SampleTex(GpuTextureHandle tex, GpuSamplerHandle samp, float u, float v, float lod = 0f)
        {
            Span<float> uv = stackalloc float[] { u, v, lod, 0f };
            device.UpdateBuffer(cb, MemoryMarshal.AsBytes(uv));
            device.ClearColor(colorTarget, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, default, pipeline, 0, 0, 4, 4));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
            device.DrawVertices(3);
            device.ClearBindings();
            return device.ReadPixels(colorTarget, 4, 4, PreviewTextureFormat.Rgba8Unorm);
        }

        // At (u=1.25, v=1.25): WrapU->0.25 (col 0), ClampV->1.0 (row 1) => exact Blue (0,0,255,255)
        byte[] pxBlue = SampleTex(tex2x2, wrapUClampV, 1.25f, 1.25f);
        Assert.Equal((byte)0, pxBlue[0]);
        Assert.Equal((byte)0, pxBlue[1]);
        Assert.Equal((byte)255, pxBlue[2]);

        // At (u=1.25, v=1.25): ClampU->1.0 (col 1), WrapV->0.25 (row 0) => exact Green (0,255,0,255)
        byte[] pxGreen = SampleTex(tex2x2, clampUWrapV, 1.25f, 1.25f);
        Assert.Equal((byte)0, pxGreen[0]);
        Assert.Equal((byte)255, pxGreen[1]);
        Assert.Equal((byte)0, pxGreen[2]);

        // 2. D3D11 GPU GenerateMips on linear Rgba8Unorm and Srgb=true Rgba8Srgb 4x4 checkerboard
        byte[] checker = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int o = (y * 4 + x) * 4;
                bool red = ((x + y) & 1) == 0;
                checker[o + 0] = red ? (byte)255 : (byte)0;
                checker[o + 1] = 0;
                checker[o + 2] = red ? (byte)0 : (byte)255;
                checker[o + 3] = 255;
            }
        }

        var linearMipTex = device.CreateTexture(
            new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Srgb: false, GenerateMips: true),
            checker,
            [new PreviewTextureSubresource(0, checker.Length, 16, checker.Length)]);

        var srgbMipTex = device.CreateTexture(
            new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource,
                Srgb: true, GenerateMips: true),
            checker,
            [new PreviewTextureSubresource(0, checker.Length, 16, checker.Length)]);

        var mip1Read = device.CreateTexture(new PreviewTextureDesc(
            2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource));
        var mip1SrgbRead = device.CreateTexture(new PreviewTextureDesc(
            2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource, Srgb: true));
        var mip2Read = device.CreateTexture(new PreviewTextureDesc(
            1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource));

        device.CopySubresource(linearMipTex, 1, 0, mip1Read, 0, 0);
        byte[] linMip1 = device.ReadPixels(mip1Read, 2, 2, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(linMip1[0], 124, 132); // Linear average of 255 and 0 = ~128
        Assert.Equal((byte)0, linMip1[1]);
        Assert.InRange(linMip1[2], 124, 132);

        device.CopySubresource(srgbMipTex, 1, 0, mip1SrgbRead, 0, 0);
        byte[] srgbMip1 = device.ReadPixels(mip1SrgbRead, 2, 2, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(srgbMip1[0], 180, 194); // sRGB-aware linear 0.5 -> sRGB ~188
        Assert.Equal((byte)0, srgbMip1[1]);
        Assert.InRange(srgbMip1[2], 180, 194);

        // UpdateTexture2D on mip 0 regenerates lower mips automatically
        byte[] solidGreen = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++) { solidGreen[i * 4 + 1] = 255; solidGreen[i * 4 + 3] = 255; }
        device.UpdateTexture2D(linearMipTex, solidGreen, rowPitch: 16);
        device.CopySubresource(linearMipTex, 2, 0, mip2Read, 0, 0);
        byte[] regeneratedMip2 = device.ReadPixels(mip2Read, 1, 1, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal((byte)0, regeneratedMip2[0]);
        Assert.Equal((byte)255, regeneratedMip2[1]);
        Assert.Equal((byte)0, regeneratedMip2[2]);
    }

    [Fact]
    public async Task D3D11AngleInterop_Continuous60HzSharedPresentContention_ZeroErrorsAndFailClosed()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        if (!TryLoadAngleDll(out nint angleLib))
        {
            _output.WriteLine("Skipping live 60Hz ANGLE contention test: av_libglesv2.dll not found on host.");
            return;
        }

        var getPlatformDisplay = TryGetDelegate<EglGetPlatformDisplayExtProc>(angleLib, "EGL_GetPlatformDisplayEXT");
        var initialize = TryGetDelegate<EglInitializeProc>(angleLib, "EGL_Initialize");
        var terminate = TryGetDelegate<EglTerminateProc>(angleLib, "EGL_Terminate");
        var chooseConfig = TryGetDelegate<EglChooseConfigProc>(angleLib, "EGL_ChooseConfig");
        var createContext = TryGetDelegate<EglCreateContextProc>(angleLib, "EGL_CreateContext");
        var destroyContext = TryGetDelegate<EglDestroyContextProc>(angleLib, "EGL_DestroyContext");
        var createPbuffer = TryGetDelegate<EglCreatePbufferSurfaceProc>(angleLib, "EGL_CreatePbufferSurface");
        var destroySurface = TryGetDelegate<EglDestroySurfaceProc>(angleLib, "EGL_DestroySurface");
        var makeCurrent = TryGetDelegate<EglMakeCurrentProc>(angleLib, "EGL_MakeCurrent");
        var glGenTextures = TryGetDelegate<GlGenTexturesProc>(angleLib, "glGenTextures");
        var glDeleteTextures = TryGetDelegate<GlDeleteTexturesProc>(angleLib, "glDeleteTextures");
        var glBindTexture = TryGetDelegate<GlBindTextureProc>(angleLib, "glBindTexture");
        var glFinish = TryGetDelegate<GlFinishProc>(angleLib, "glFinish");

        if (getPlatformDisplay == null || initialize == null || terminate == null || chooseConfig == null ||
            createContext == null || destroyContext == null || createPbuffer == null || destroySurface == null ||
            makeCurrent == null || glGenTextures == null || glDeleteTextures == null || glBindTexture == null)
        {
            _output.WriteLine("Skipping live 60Hz ANGLE contention test: required ANGLE entry points missing.");
            return;
        }

        const uint EglPlatformAngle = 0x3202;
        const int EglPlatformAngleType = 0x3203;
        const int EglPlatformAngleTypeD3D11 = 0x3208;
        const int EglNone = 0x3038;
        const int EglRedSize = 0x3024, EglGreenSize = 0x3023, EglBlueSize = 0x3022, EglAlphaSize = 0x3021;
        const int EglSurfaceType = 0x3033, EglPbufferBit = 0x0001;
        const int EglRenderableType = 0x3040, EglOpenGlEs3Bit = 0x0040;
        const int EglContextClientVersion = 0x3098;
        const int EglWidth = 0x3057, EglHeight = 0x3056;
        const uint GlTexture2D = 0x0DE1;

        const int width = 128, height = 128;
        const int targetFrames = 120;

        var eglReadyTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eglBothLockedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eglBothReleasedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eglExitTcs = new TaskCompletionSource<(int Presented, int MaxAcquiredAfterDraw)>(TaskCreationOptions.RunContinuationsAsynchronously);

        nint seedHandle0 = 0;
        nint seedHandle1 = 0;
        nint seedHandle2 = 0;
        nint latestHandle = 0;
        // Phase: 0 = waiting for seeds, 1 = continuous 60Hz present loop, 2 = lock all 3 slots, 3 = release all & exit
        int phase = 0;

        // Run ANGLE EGL strictly on a dedicated thread to preserve EGL thread affinity.
        var eglThread = new Thread(() =>
        {
            nint display = getPlatformDisplay(EglPlatformAngle, 0, [EglPlatformAngleType, EglPlatformAngleTypeD3D11, EglNone]);
            if (display == 0 || initialize(display, out _, out _) == 0)
            {
                eglReadyTcs.TrySetResult(0L);
                eglExitTcs.TrySetResult((0, 0));
                return;
            }

            nint context = 0, pbuffer = 0;
            uint glTex0 = 0, glTex1 = 0, glTex2 = 0;
            try
            {
                nint[] cfgs = new nint[1];
                if (chooseConfig(
                    display,
                    [EglSurfaceType, EglPbufferBit, EglRenderableType, EglOpenGlEs3Bit, EglRedSize, 8, EglGreenSize, 8, EglBlueSize, 8, EglAlphaSize, 8, EglNone],
                    cfgs, 1, out int numCfg) == 0 || numCfg <= 0 || cfgs[0] == 0)
                {
                    eglReadyTcs.TrySetResult(0L);
                    eglExitTcs.TrySetResult((0, 0));
                    return;
                }

                pbuffer = createPbuffer(display, cfgs[0], [EglWidth, 32, EglHeight, 32, EglNone]);
                context = createContext(display, cfgs[0], 0, [EglContextClientVersion, 3, EglNone]);
                if (makeCurrent(display, pbuffer, pbuffer, context) == 0)
                {
                    eglReadyTcs.TrySetResult(0L);
                    eglExitTcs.TrySetResult((0, 0));
                    return;
                }

                using var interop = new D3D11AngleInterop();
                if (!interop.IsAvailable || !interop.TryQueryAdapterLuid(out long angleLuid))
                {
                    eglReadyTcs.TrySetResult(0L);
                    eglExitTcs.TrySetResult((0, 0));
                    return;
                }

                uint[] texIds = new uint[3];
                glGenTextures(3, texIds);
                glTex0 = texIds[0];
                glTex1 = texIds[1];
                glTex2 = texIds[2];

                eglReadyTcs.TrySetResult(angleLuid);

                var surfaceByHandle = new Dictionary<nint, nint>();
                nint GetSurface(nint h)
                {
                    if (!surfaceByHandle.TryGetValue(h, out nint s))
                    {
                        if (!interop.TryWrapSharedTexture(h, width, height, out s))
                        {
                            throw new InvalidOperationException($"TryWrapSharedTexture failed (EGL=0x{interop.LastEglError:X4}).");
                        }
                        surfaceByHandle[h] = s;
                    }
                    return s;
                }

                // Wait for seed handles (phase -> 1)
                while (Volatile.Read(ref phase) == 0)
                {
                    Thread.Sleep(1);
                }

                int presented = 0;
                int maxAcquiredAfterDraw = 0;
                while (Volatile.Read(ref phase) == 1)
                {
                    nint h = Volatile.Read(ref latestHandle);
                    if (h == 0) { Thread.Sleep(1); continue; }
                    nint s = GetSurface(h);
                    glBindTexture(GlTexture2D, glTex0);
                    if (interop.BindTexImage(s, timeoutMs: 2u, out _))
                    {
                        try
                        {
                            glFinish?.Invoke();
                            presented++;
                        }
                        finally
                        {
                            interop.ReleaseTexImage(s);
                        }
                    }
                    glBindTexture(GlTexture2D, 0);
                    int after = interop.ActiveAcquiredSurfaceCount;
                    if (after > maxAcquiredAfterDraw) maxAcquiredAfterDraw = after;
                }

                // Phase 2: deliberately acquire ALL 3 shared slots to verify fail-closed D3D11SharedPresentBusyException
                if (Volatile.Read(ref phase) == 2)
                {
                    nint s0 = GetSurface(Volatile.Read(ref seedHandle0));
                    nint s1 = GetSurface(Volatile.Read(ref seedHandle1));
                    nint s2 = GetSurface(Volatile.Read(ref seedHandle2));
                    glBindTexture(GlTexture2D, glTex0);
                    bool ok0 = interop.BindTexImage(s0, timeoutMs: 50u, out _);
                    glBindTexture(GlTexture2D, glTex1);
                    bool ok1 = interop.BindTexImage(s1, timeoutMs: 50u, out _);
                    glBindTexture(GlTexture2D, glTex2);
                    bool ok2 = interop.BindTexImage(s2, timeoutMs: 50u, out _);
                    eglBothLockedTcs.TrySetResult(ok0 && ok1 && ok2 ? interop.ActiveAcquiredSurfaceCount : -1);

                    while (Volatile.Read(ref phase) == 2)
                    {
                        Thread.Sleep(1);
                    }

                    glBindTexture(GlTexture2D, glTex2);
                    interop.ReleaseTexImage(s2);
                    glBindTexture(GlTexture2D, glTex1);
                    interop.ReleaseTexImage(s1);
                    glBindTexture(GlTexture2D, glTex0);
                    interop.ReleaseTexImage(s0);
                    glBindTexture(GlTexture2D, 0);
                    eglBothReleasedTcs.TrySetResult(interop.ActiveAcquiredSurfaceCount);
                }

                foreach (var s in surfaceByHandle.Values)
                {
                    interop.DestroySurface(s);
                }
                eglExitTcs.TrySetResult((presented, maxAcquiredAfterDraw));
            }
            catch (Exception ex)
            {
                eglReadyTcs.TrySetException(ex);
                eglBothLockedTcs.TrySetException(ex);
                eglBothReleasedTcs.TrySetException(ex);
                eglExitTcs.TrySetException(ex);
            }
            finally
            {
                if (glTex0 != 0) glDeleteTextures(1, [glTex0]);
                if (glTex1 != 0) glDeleteTextures(1, [glTex1]);
                if (glTex2 != 0) glDeleteTextures(1, [glTex2]);
                _ = makeCurrent(display, 0, 0, 0);
                if (context != 0) _ = destroyContext(display, context);
                if (pbuffer != 0) _ = destroySurface(display, pbuffer);
                _ = terminate(display);
            }
        })
        { IsBackground = true, Name = "ANGLE-60Hz-Contention-Test" };
        eglThread.Start();

        try
        {
            long angleLuid = await eglReadyTcs.Task;
            if (angleLuid == 0L)
            {
                _output.WriteLine("Skipping live 60Hz ANGLE contention test: ANGLE EGL D3D11 display unavailable.");
                Volatile.Write(ref phase, 3);
                await eglExitTcs.Task;
                return;
            }

            using var worker = new Scene3DShaderViewWorker(preferredAdapterLuid: angleLuid, enableSharedPresent: true);

            var view = NumericsMatrix4x4.CreateLookAt(new NumericsVector3(0f, 2f, -5f), NumericsVector3.Zero, NumericsVector3.UnitY);
            var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
            var sharedOpts = new Scene3DShaderRenderOptions(
                EnableShadows: false, EnableSkybox: false, EnableFog: false,
                UseSharedPresent: true, RequireCpuReadback: false, UnifiedMode: true);

            // Seed all three triple-buffered handles
            var seed0 = await worker.ScheduleRender((r, ct) => r.Render([], view, proj, new NumericsVector3(0f, 2f, -5f), width, height, 0f, ct, sharedOpts));
            var seed1 = await worker.ScheduleRender((r, ct) => r.Render([], view, proj, new NumericsVector3(0f, 2f, -5f), width, height, 0.016f, ct, sharedOpts));
            var seed2 = await worker.ScheduleRender((r, ct) => r.Render([], view, proj, new NumericsVector3(0f, 2f, -5f), width, height, 0.032f, ct, sharedOpts));
            Assert.NotEqual(0, seed0.SharedPresentHandle);
            Assert.NotEqual(0, seed1.SharedPresentHandle);
            Assert.NotEqual(0, seed2.SharedPresentHandle);
            Assert.NotEqual(seed0.SharedPresentHandle, seed1.SharedPresentHandle);
            Assert.NotEqual(seed1.SharedPresentHandle, seed2.SharedPresentHandle);
            Assert.NotEqual(seed0.SharedPresentHandle, seed2.SharedPresentHandle);
            Assert.Empty(seed0.RgbaPixels);
            Assert.Empty(seed1.RgbaPixels);
            Assert.Empty(seed2.RgbaPixels);

            Volatile.Write(ref seedHandle0, seed0.SharedPresentHandle);
            Volatile.Write(ref seedHandle1, seed1.SharedPresentHandle);
            Volatile.Write(ref seedHandle2, seed2.SharedPresentHandle);
            Volatile.Write(ref latestHandle, seed2.SharedPresentHandle);
            Volatile.Write(ref phase, 1);

            // 1. Concurrent 60Hz+ Walk-Mode stress: producer renders 120 continuous frames while ANGLE
            //    presents via per-draw acquire -> blit -> release (never holding keyed mutex across frames).
            int producerSucceeded = 0;
            int producerErrors = 0;
            int cpuReadbackFallbacks = 0;
            for (int f = 0; f < targetFrames; f++)
            {
                var v = NumericsMatrix4x4.CreateLookAt(new NumericsVector3(MathF.Sin(f * 0.07f) * 3f, 2f, -5f), NumericsVector3.Zero, NumericsVector3.UnitY);
                try
                {
                    var frame = await worker.ScheduleRender((r, ct) => r.Render([], v, proj, new NumericsVector3(0f, 2f, -5f), width, height, f * 0.016f, ct, sharedOpts));
                    if (frame.SharedPresentHandle != 0)
                    {
                        Volatile.Write(ref latestHandle, frame.SharedPresentHandle);
                        producerSucceeded++;
                    }
                    if (frame.RgbaPixels != null && frame.RgbaPixels.Length > 0)
                    {
                        cpuReadbackFallbacks++;
                    }
                }
                catch (Exception)
                {
                    producerErrors++;
                }
                await Task.Delay(4);
            }

            // 2. Fail-closed verification: lock ALL 3 shared slots simultaneously on ANGLE thread,
            //    assert D3D11 shared present throws D3D11SharedPresentBusyException (never CPU readback),
            //    then release all and confirm immediate zero-copy recovery.
            Volatile.Write(ref phase, 2);
            int lockedCount = await eglBothLockedTcs.Task;
            Assert.Equal(3, lockedCount);

            var busyEx = await Assert.ThrowsAsync<D3D11SharedPresentBusyException>(() =>
                worker.ScheduleRender((r, ct) => r.Render([], view, proj, new NumericsVector3(0f, 2f, -5f), width, height, 2.0f, ct, sharedOpts)));
            Assert.IsAssignableFrom<InvalidOperationException>(busyEx);

            Volatile.Write(ref phase, 3);
            int afterReleaseCount = await eglBothReleasedTcs.Task;
            Assert.Equal(0, afterReleaseCount);

            var recovered = await worker.ScheduleRender((r, ct) => r.Render([], view, proj, new NumericsVector3(0f, 2f, -5f), width, height, 2.1f, ct, sharedOpts));
            Assert.NotEqual(0, recovered.SharedPresentHandle);
            Assert.Empty(recovered.RgbaPixels);

            var (consumerPresented, maxAcquiredAfterDraw) = await eglExitTcs.Task;
            _output.WriteLine($"60Hz contention stress: producer={producerSucceeded}/{targetFrames}, errors={producerErrors}, readbacks={cpuReadbackFallbacks}, consumerPresented={consumerPresented}");
            Assert.Equal(targetFrames, producerSucceeded);
            Assert.Equal(0, producerErrors);
            Assert.Equal(0, cpuReadbackFallbacks);
            Assert.True(consumerPresented > 0);
            Assert.Equal(0, maxAcquiredAfterDraw);
        }
        finally
        {
            Volatile.Write(ref phase, 3);
            eglThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglGetPlatformDisplayExtProc(uint platform, nint nativeDisplay, int[] attribList);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglInitializeProc(nint display, out int major, out int minor);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglTerminateProc(nint display);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglChooseConfigProc(nint display, int[] attribList, [Out] nint[] configs, int configSize, out int numConfig);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglCreateContextProc(nint display, nint config, nint shareContext, int[] attribList);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglDestroyContextProc(nint display, nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglCreatePbufferSurfaceProc(nint display, nint config, int[] attribList);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglDestroySurfaceProc(nint display, nint surface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglMakeCurrentProc(nint display, nint draw, nint read, nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGenTexturesProc(int n, [Out] uint[] textures);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteTexturesProc(int n, uint[] textures);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlBindTextureProc(uint target, uint texture);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlFinishProc();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGenFramebuffersProc(int n, [Out] uint[] framebuffers);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteFramebuffersProc(int n, uint[] framebuffers);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlBindFramebufferProc(uint target, uint framebuffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlFramebufferTexture2DProc(uint target, uint attachment, uint textarget, uint texture, int level);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlCheckFramebufferStatusProc(uint target);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlGetErrorProc();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlReadPixelsProc(int x, int y, int width, int height, uint format, uint type, [Out] byte[] pixels);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlTexParameteriProc(uint target, uint pname, int param);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlCreateShaderProc(uint type);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteShaderProc(uint shader);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlShaderSourceProc(uint shader, int count, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string[] sources, int[]? lengths);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlCompileShaderProc(uint shader);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlCreateProgramProc();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteProgramProc(uint program);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlAttachShaderProc(uint program, uint shader);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlLinkProgramProc(uint program);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlUseProgramProc(uint program);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlViewportProc(int x, int y, int width, int height);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDrawArraysProc(uint mode, int first, int count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlClearColorProc(float r, float g, float b, float a);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlClearProc(uint mask);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGetShaderivProc(uint shader, uint pname, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlGetProgramivProc(uint program, uint pname, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseProc(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerProc(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeProc(nint self);

    private static T? TryGetDelegate<T>(nint lib, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(lib, name, out nint addr) && addr != 0
            ? Marshal.GetDelegateForFunctionPointer<T>(addr)
            : null;

    private static bool TryLoadAngleDll(out nint handle)
    {
        if (NativeLibrary.TryLoad("av_libglesv2.dll", typeof(D3D11AngleInterop).Assembly, null, out handle))
        {
            return true;
        }
        return NativeLibrary.TryLoad("av_libglesv2.dll", out handle);
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] srcData,
        nuint srcDataSize,
        nint sourceName,
        nint defines,
        nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1,
        uint flags2,
        out nint code,
        out nint errorMsgs);

    private static byte[] CompileHlsl(string hlsl, string entryPoint, string profile)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, 0, 0, 0, entryPoint, profile, 0, 0, out nint codeBlob, out nint errBlob);

        try
        {
            if (hr < 0 || codeBlob == 0)
            {
                string errText = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compilation ({profile}/{entryPoint}) failed: {errText}");
            }

            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            ReleaseCom(errBlob);
            ReleaseCom(codeBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerProc>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeProc>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));
        nint ptr = getPtr(blob);
        int size = checked((int)getSize(blob));
        if (ptr == 0 || size == 0)
        {
            return [];
        }
        var data = new byte[size];
        Marshal.Copy(ptr, data, 0, size);
        return data;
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
}
