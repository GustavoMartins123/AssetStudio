#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class PostProcessingIsolationAndHdrFidelityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [StructLayout(LayoutKind.Sequential)]
    private struct BloomCb
    {
        public Vec4 Params0;
        public Vec4 Params1;
        public Vec4 AnisoParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SsaoCb
    {
        public Mat4 InvViewProj;
        public Vec4 ScreenSize;
        public Vec4 Projection;
        public Vec4 Filter;
        public Vec4 ModeParams;
        public Vec4 WeightParams;
        public Mat4 ViewMatrix;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DofCb
    {
        public Vec4 Params0;
        public Vec4 Params1;
        public Vec4 Params2;
        public Vec4 ZBufferParams;
        public Vec4 Params4;
        public Vec4 BokehParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MotionBlurCb
    {
        public Mat4 InvViewProj;
        public Mat4 PrevViewProj;
        public Vec4 Params0;
        public Vec4 Params1;
        public Vec4 Params2;
        public Vec4 Params3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaniniCb
    {
        public Vec4 Params0;
        public Vec4 Params1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LensDistortionCb
    {
        public Vec4 LensP1;
        public Vec4 LensP2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CaCb
    {
        public Vec4 CaParams;
        public Vec4 LensP1;
        public Vec4 LensP2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GradingCb
    {
        public Vec4 CameraColor;
        public Vec4 ColorFilterAndHue;
        public Vec4 BloomTintAndIntensity;
        public Vec4 BloomDirtParams;
        public Vec4 WhiteBalanceCoeffs;
        public Vec4 LggLift;
        public Vec4 LggGamma;
        public Vec4 LggGain;
        public Vec4 SmhShadows;
        public Vec4 SmhMidtones;
        public Vec4 SmhHighlights;
        public Vec4 SmhRanges;
        public Vec4 ChannelMixerR;
        public Vec4 ChannelMixerG;
        public Vec4 ChannelMixerB;
        public Vec4 SplitToningShadows;
        public Vec4 SplitToningHighlights;
        public Vec4 CurvesAndLutParams;
        public Vec4 LutDims;
        public Vec4 ExtLutDims;
        public Vec4 CustomToneParams0;
        public Vec4 CustomToneParams1;
        public Vec4 IsolationFlags0;
        public Vec4 IsolationFlags1;
        public Vec4 IsolationFlags2;
        public Vec4 VignetteParams0;
        public Vec4 VignetteParams1;
        public Vec4 VignetteColor;
        public Vec4 LensP1;
        public Vec4 LensP2;
        public Vec4 BloomThreshold;
        public Vec4 DirtScaleOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FinalLdrCb
    {
        public Vec4 GrainParams0;
        public Vec4 GrainParams1;
        public Vec4 GrainParams2;
        public Vec4 OutputParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExposureResolveCb
    {
        public Vec4 Limits;
        public Vec4 Meter;
        public Vec4 Adaptation;
        public Vec4 CurveParams;
        public Vec4 ExtraResolve;
    }

    private readonly record struct BackendChoice(ShaderPreviewBackendKind Kind, bool ForceSoftware);

    private static BackendChoice[] GetRequiredBackends()
    {
        var choices = new List<BackendChoice>(3);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            choices.Add(new(ShaderPreviewBackendKind.Direct3D11, false));
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, true));
        }
        else
        {
            Assert.Fail("Vulkan backend must be available (hardware or software).");
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, true));
        }
        else
        {
            Assert.Fail("OpenGL backend must be available (hardware or software).");
        }

        return choices.ToArray();
    }

    private static IShaderPreviewDevice CreateDevice(BackendChoice backend) =>
        Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);

    private static byte[] ReadEmbeddedDxbc(string resourceName)
    {
        using var stream = typeof(SceneRendererBuiltinShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"Missing embedded DXBC resource '{resourceName}'.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static GpuGraphicsPipelineHandle CreateFullscreenPipeline(
        IShaderPreviewDevice device,
        byte[] psDxbc,
        PreviewTextureFormat colorFormat = PreviewTextureFormat.Rgba16Float)
    {
        return device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
            Fragment: SceneRendererBuiltinShaders.CreateStage(psDxbc),
            State: new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            },
            VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
            VertexStride: 0,
            ColorTargetFormats: [colorFormat]));
    }

    private static byte[] PackRgba16Float(int w, int h, Func<int, int, Vec4> gen)
    {
        var halfs = new Half[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Vec4 c = gen(x, y);
                int idx = (y * w + x) * 4;
                halfs[idx + 0] = (Half)c.X;
                halfs[idx + 1] = (Half)c.Y;
                halfs[idx + 2] = (Half)c.Z;
                halfs[idx + 3] = (Half)c.W;
            }
        }
        return MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
    }

    private static byte[] PackR32Float(int w, int h, Func<int, int, float> gen)
    {
        var floats = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                floats[y * w + x] = gen(x, y);
            }
        }
        return MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
    }

    private static Vec4 ReadHalfPixel(byte[] bytes, int width, int x, int y)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
        int idx = (y * width + x) * 4;
        return new Vec4((float)halfs[idx], (float)halfs[idx + 1], (float)halfs[idx + 2], (float)halfs[idx + 3]);
    }

    private static float ReadRg16R(byte[] bytes, int width, int x, int y)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
        return (float)halfs[(y * width + x) * 2];
    }

    private static float MaxAbsDelta(byte[] aBytes, byte[] bBytes)
    {
        var a = MemoryMarshal.Cast<byte, Half>(aBytes.AsSpan());
        var b = MemoryMarshal.Cast<byte, Half>(bBytes.AsSpan());
        float max = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float da = (float)a[i];
            float db = (float)b[i];
            Assert.True(float.IsFinite(da) && float.IsFinite(db), $"Non-finite pixel at half index {i}: a={da}, b={db}.");
            max = MathF.Max(max, MathF.Abs(da - db));
        }
        return max;
    }

    private static void AssertAllFinite(byte[] rgba16Bytes, string label)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(rgba16Bytes.AsSpan());
        for (int i = 0; i < halfs.Length; i++)
        {
            Assert.True(float.IsFinite((float)halfs[i]), $"{label}: non-finite value at half index {i}.");
        }
    }

    private static GradingCb NeutralGradingCb(float mode = 4f) => new()
    {
        CameraColor = new Vec4(1f, 1f, 1f, mode),
        ColorFilterAndHue = new Vec4(1f, 1f, 1f, 0f),
        BloomTintAndIntensity = new Vec4(1f, 1f, 1f, 0f),
        BloomDirtParams = new Vec4(0f, 0f, 0f, 0f),
        WhiteBalanceCoeffs = new Vec4(1f, 1f, 1f, 0f),
        LggLift = new Vec4(0f, 0f, 0f, 0f),
        LggGamma = new Vec4(1f, 1f, 1f, 0f),
        LggGain = new Vec4(1f, 1f, 1f, 0f),
        SmhShadows = new Vec4(1f, 1f, 1f, 0f),
        SmhMidtones = new Vec4(1f, 1f, 1f, 0f),
        SmhHighlights = new Vec4(1f, 1f, 1f, 0f),
        SmhRanges = new Vec4(0f, 0.3f, 0.55f, 1f),
        ChannelMixerR = new Vec4(1f, 0f, 0f, 0f),
        ChannelMixerG = new Vec4(0f, 1f, 0f, 0f),
        ChannelMixerB = new Vec4(0f, 0f, 1f, 0f),
        SplitToningShadows = new Vec4(0.5f, 0.5f, 0.5f, 0f),
        SplitToningHighlights = new Vec4(0.5f, 0.5f, 0.5f, 0f),
        CurvesAndLutParams = new Vec4(0f, 0f, 0f, 0f),
        LutDims = new Vec4(16f, 1f / 256f, 1f / 16f, 0f),
        ExtLutDims = new Vec4(16f, 1f / 256f, 1f / 16f, 0f),
        CustomToneParams0 = new Vec4(0f, 0.5f, 0f, 0.5f),
        CustomToneParams1 = new Vec4(0f, 1f, 1f, 0f),
        LensP1 = default,
        LensP2 = default,
        BloomThreshold = default,
        DirtScaleOffset = new Vec4(1f, 1f, 0f, 0f),
        IsolationFlags0 = Vec4.Zero,
        IsolationFlags1 = Vec4.Zero,
        IsolationFlags2 = new Vec4(0f, 0f, 1f, 0f)
    };

    private static GpuTextureHandle CreateImmutable2DHalf(IShaderPreviewDevice device, int w, int h, Func<int, int, Vec4> gen)
    {
        byte[] data = PackRgba16Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 8, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource),
            data, [sub]);
    }

    private static GpuTextureHandle CreateImmutable2DR32(IShaderPreviewDevice device, int w, int h, Func<int, int, float> gen)
    {
        byte[] data = PackR32Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 4, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
            data, [sub]);
    }

    private static GpuTextureHandle CreateLutStrip(IShaderPreviewDevice device, int n, Func<float, float, float, Vec3> fn)
    {
        int w = n * n;
        int h = n;
        return CreateImmutable2DHalf(device, w, h, (x, y) =>
        {
            int bIdx = x / n;
            int rIdx = x % n;
            float r = rIdx / (float)(n - 1);
            float g = y / (float)(n - 1);
            float b = bIdx / (float)(n - 1);
            return new Vec4(fn(r, g, b), 1f);
        });
    }

    private static GpuTextureHandle CreateLut3D(IShaderPreviewDevice device, int n, Func<float, float, float, Vec3> fn)
    {
        var halfs = new Half[n * n * n * 4];
        for (int z = 0; z < n; z++)
        {
            for (int y = 0; y < n; y++)
            {
                for (int x = 0; x < n; x++)
                {
                    Vec3 c = fn(x / (float)(n - 1), y / (float)(n - 1), z / (float)(n - 1));
                    int i = ((z * n + y) * n + x) * 4;
                    halfs[i + 0] = (Half)c.X;
                    halfs[i + 1] = (Half)c.Y;
                    halfs[i + 2] = (Half)c.Z;
                    halfs[i + 3] = (Half)1f;
                }
            }
        }
        byte[] data = MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
        int rowPitch = n * 8;
        int slicePitch = rowPitch * n;
        var sub = new PreviewTextureSubresource(0, data.Length, rowPitch, slicePitch);
        return device.CreateTexture(new PreviewTextureDesc(
            n, n, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource,
            ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: n),
            data, [sub]);
    }

    [Fact]
    public void IsolatedGradingTonemapAndPostFxPasses_AllEffectsAndHdrPreservation_AcrossBackends()
    {
        const int w = 32;
        const int h = 32;

        byte[] gradingDxbc = ReadEmbeddedDxbc("PostFxColorGradingTonemap.dxbc");
        byte[] finalLdrDxbc = ReadEmbeddedDxbc("PostFxFinalLdr.dxbc");
        byte[] bloomDxbc = ReadEmbeddedDxbc("HdrpBloomFilter.dxbc");
        byte[] ssaoDxbc = ReadEmbeddedDxbc("HdrpSsao.dxbc");
        byte[] stopNanDxbc = ReadEmbeddedDxbc("PostFxStopNaN.dxbc");
        byte[] dofDxbc = ReadEmbeddedDxbc("PostFxDof.dxbc");
        byte[] mbDxbc = ReadEmbeddedDxbc("PostFxMotionBlur.dxbc");
        byte[] paniniDxbc = ReadEmbeddedDxbc("PostFxPanini.dxbc");
        byte[] ldDxbc = ReadEmbeddedDxbc("PostFxLensDistortion.dxbc");
        byte[] caDxbc = ReadEmbeddedDxbc("PostFxChromaticAberration.dxbc");

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var linearSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var wrapSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 0));
                var pointSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource));
                var rtAux = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource));
                var aoRt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rg16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                // Source HDR texture containing values well above 1.0 (4.5 linear) and color variation.
                var hdrSrc = CreateImmutable2DHalf(device, w, h, (x, y) =>
                {
                    float grad = x / (float)(w - 1);
                    if (x >= w / 2 - 2 && x <= w / 2 + 2 && y >= h / 2 - 2 && y <= h / 2 + 2)
                        return new Vec4(5.0f, 3.0f, 1.5f, 1f);
                    return new Vec4(0.2f + grad * 0.8f, 0.35f, 0.55f - grad * 0.3f, 1f);
                });
                var nanSrc = CreateImmutable2DHalf(device, w, h, (x, y) => x == 4 && y == 4
                    ? new Vec4(float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.NaN)
                    : new Vec4(4.0f, 1.0f, 0.5f, 1f));
                var blackTex = CreateImmutable2DHalf(device, 4, 4, (_, _) => Vec4.Zero);
                var whiteExp = CreateImmutable2DHalf(device, 1, 1, (_, _) => Vec4.One);
                var bloomBright = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(1.0f, 0.8f, 0.4f, 1f));
                var dirtTex = CreateImmutable2DHalf(device, 4, 4, (_, _) => new Vec4(1f, 0.25f, 0.25f, 1f));
                var curvesTex = CreateImmutable2DHalf(device, 64, 2, (x, y) => y == 0
                    ? new Vec4(MathF.Pow(x / 63f, 0.8f), x / 63f, x / 63f, x / 63f)
                    : new Vec4(0.5f, 0.5f, 0.5f, 0.5f));
                var lut2D = CreateLutStrip(device, 16, (r, g, b) => new Vec3(b * 4f, g * 4f, r * 4f));
                var lut3D = CreateLut3D(device, 16, (r, g, b) => new Vec3(MathF.Min(1f, r * 0.5f), MathF.Min(1f, g * 1.4f), b));
                var extLut2D = CreateLutStrip(device, 16, (r, g, b) => new Vec3(r * 0.7f, g * 0.7f, b * 0.9f));
                var extLut3D = CreateLut3D(device, 16, (r, g, b) => new Vec3(r * 0.6f, g * 0.8f, b * 0.8f));
                var specLut = CreateImmutable2DHalf(device, 16, 1, (x, _) => new Vec4(x < 6 ? 1f : 0f, x is >= 5 and <= 10 ? 1f : 0f, x > 9 ? 1f : 0f, 1f));
                var maskTex = CreateImmutable2DHalf(device, 8, 8, (x, _) => new Vec4(1f, 1f, 1f, x < 4 ? 0f : 1f));
                var grainTex = CreateImmutable2DHalf(device, 8, 8, (x, y) => new Vec4(0.5f, 0.5f, 0.5f, ((x + y) & 1) == 0 ? 0.9f : 0.1f));

                // StopNaN clears NaN/Inf while preserving HDR 4.0.
                var stopNanPipe = CreateFullscreenPipeline(device, stopNanDxbc);
                device.SetRenderPass(new PreviewRenderPassDesc(rt, default, stopNanPipe, 0, 0, w, h));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, nanSrc);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, pointSamp);
                device.DrawVertices(3);
                device.ClearBindings();
                byte[] stopNanPx = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                AssertAllFinite(stopNanPx, $"StopNaN/{backend.Kind}");
                Assert.Equal(4.0f, ReadHalfPixel(stopNanPx, w, 10, 10).X, precision: 2);

                // Bloom filter prefilter & dirt check.
                var bloomPipe = CreateFullscreenPipeline(device, bloomDxbc);
                var bloomCb = device.CreateBuffer<BloomCb>([new BloomCb
                {
                    Params0 = new Vec4(1f, 0.5f, 0.5f, 0.7f),
                    Params1 = new Vec4(1f / w, 1f / h, 65000f, 0f),
                    AnisoParams = new Vec4(0.5f, 1f, 0.7f, 0f)
                }], PreviewBufferKind.Constant, mutable: true);
                device.SetRenderPass(new PreviewRenderPassDesc(rt, default, bloomPipe, 0, 0, w, h));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, bloomCb);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, hdrSrc);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, blackTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                device.DrawVertices(3);
                device.ClearBindings();
                byte[] bloomOut = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                Assert.True(ReadHalfPixel(bloomOut, w, w / 2, h / 2).X > 0.5f, $"{backend.Kind}: bloom prefilter must pass HDR > threshold.");

                // Unified ColorGrading + Tonemapping isolation tests.
                var gradePipe = CreateFullscreenPipeline(device, gradingDxbc);
                var gradeCbBuf = device.CreateBuffer<GradingCb>([default], PreviewBufferKind.Constant, mutable: true);

                byte[] RunGrade(GradingCb cb, GpuTextureHandle? l2 = null, GpuTextureHandle? l3 = null, GpuTextureHandle? ext2 = null, GpuTextureHandle? ext3 = null)
                {
                    device.UpdateBuffer<GradingCb>(gradeCbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, gradePipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, gradeCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, hdrSrc);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, bloomBright);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, whiteExp);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, dirtTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, curvesTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, l2 ?? lut2D);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, l3 ?? lut3D);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, ext2 ?? extLut2D);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 8, ext3 ?? extLut3D);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, maskTex);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"Grading/{backend.Kind}");
                    return px;
                }

                byte[] baseline = RunGrade(NeutralGradingCb(mode: 4f));
                // Baseline preserves HDR pixel > 1.0 prior to tonemapping.
                Assert.True(ReadHalfPixel(baseline, w, w / 2, h / 2).X > 4.0f, $"{backend.Kind}: baseline HDR must remain > 4.0.");

                var cbBloom = NeutralGradingCb(4f) with { BloomTintAndIntensity = new Vec4(1f, 1f, 1f, 0.8f), BloomDirtParams = new Vec4(0.5f, 0f, 0f, 0f), IsolationFlags0 = new Vec4(1f, 0f, 0f, 0f) };
                var cbWb = NeutralGradingCb(4f) with { WhiteBalanceCoeffs = new Vec4(1.3f, 1f, 0.7f, 1f), IsolationFlags0 = new Vec4(0f, 1f, 0f, 0f) };
                var cbCaAdj = NeutralGradingCb(4f) with { CameraColor = new Vec4(2f, 1.25f, 0.5f, 4f), ColorFilterAndHue = new Vec4(1f, 0.9f, 0.8f, 0.1f), IsolationFlags0 = new Vec4(0f, 0f, 1f, 0f) };
                var cbMix = NeutralGradingCb(4f) with { ChannelMixerR = new Vec4(0f, 1f, 0f, 1f), ChannelMixerG = new Vec4(1f, 0f, 0f, 1f), ChannelMixerB = new Vec4(0f, 0f, 1f, 1f), IsolationFlags0 = new Vec4(0f, 0f, 0f, 1f) };
                var cbSplit = NeutralGradingCb(4f) with { SplitToningShadows = new Vec4(0.2f, 0.4f, 0.9f, 0f), SplitToningHighlights = new Vec4(1.0f, 0.6f, 0.2f, 1f), IsolationFlags1 = new Vec4(1f, 0f, 0f, 0f) };
                var cbLgg = NeutralGradingCb(4f) with { LggLift = new Vec4(0.1f, 0f, -0.05f, 1f), LggGamma = new Vec4(1.1f, 1f, 0.9f, 0f), LggGain = new Vec4(1.2f, 1f, 0.85f, 0f), IsolationFlags1 = new Vec4(0f, 1f, 0f, 0f) };
                var cbSmh = NeutralGradingCb(4f) with { SmhShadows = new Vec4(0.8f, 0.9f, 1.2f, 1f), SmhMidtones = new Vec4(1.05f, 1f, 0.95f, 0f), SmhHighlights = new Vec4(1.2f, 1.0f, 0.85f, 0f), IsolationFlags1 = new Vec4(0f, 0f, 1f, 0f) };
                var cbCurves = NeutralGradingCb(4f) with { CurvesAndLutParams = new Vec4(1f, 0f, 0f, 0f), IsolationFlags1 = new Vec4(0f, 0f, 0f, 1f) };
                var cbLut2D = NeutralGradingCb(4f) with { CurvesAndLutParams = new Vec4(0f, 1f, 1f, 1f), IsolationFlags2 = new Vec4(1f, 0f, 1f, 0f) };
                var cbLut3D = NeutralGradingCb(4f) with { CurvesAndLutParams = new Vec4(0f, 1f, 2f, 1f), IsolationFlags2 = new Vec4(1f, 0f, 1f, 0f) };
                var cbNeutral = NeutralGradingCb(5f) with { IsolationFlags2 = new Vec4(0f, 1f, 1f, 0f) };
                var cbAces = NeutralGradingCb(6f) with { IsolationFlags2 = new Vec4(0f, 1f, 1f, 0f) };
                var cbCustom = NeutralGradingCb(9f) with { CustomToneParams0 = new Vec4(0.5f, 0.3f, 0.4f, 0.6f), CustomToneParams1 = new Vec4(0.2f, 1.1f, 1f, 0f), IsolationFlags2 = new Vec4(0f, 1f, 1f, 0f) };
                var cbExtAndLut = NeutralGradingCb(10f) with
                {
                    CurvesAndLutParams = new Vec4(0f, 1f, 1f, 1f),
                    ExtLutDims = new Vec4(16f, 1f / 256f, 1f / 16f, 1f),
                    IsolationFlags2 = new Vec4(1f, 1f, 1f, 0f)
                };

                byte[] bloomOutG = RunGrade(cbBloom);
                byte[] wbOut = RunGrade(cbWb);
                byte[] caAdjOut = RunGrade(cbCaAdj);
                byte[] mixOut = RunGrade(cbMix);
                byte[] splitOut = RunGrade(cbSplit);
                byte[] lggOut = RunGrade(cbLgg);
                byte[] smhOut = RunGrade(cbSmh);
                byte[] curvesOut = RunGrade(cbCurves);
                byte[] lut2DOut = RunGrade(cbLut2D);
                byte[] lut3DOut = RunGrade(cbLut3D);
                byte[] neutralOut = RunGrade(cbNeutral);
                byte[] acesOut = RunGrade(cbAces);
                byte[] customOut = RunGrade(cbCustom);
                byte[] extOut = RunGrade(cbExtAndLut);

                Assert.True(MaxAbsDelta(baseline, bloomOutG) > 0.1f, "Bloom isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, wbOut) > 0.05f, "WhiteBalance isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, caAdjOut) > 0.1f, "ColorAdjustments isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, mixOut) > 0.05f, "ChannelMixer isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, splitOut) > 0.02f, "SplitToning isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, lggOut) > 0.02f, "LiftGammaGain isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, smhOut) > 0.02f, "SMH isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, curvesOut) > 0.02f, "ColorCurves isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, lut2DOut) > 0.05f, "2D LUT isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, lut3DOut) > 0.05f, "3D LUT isolated delta expected");
                Assert.True(MaxAbsDelta(baseline, neutralOut) > 0.5f, "Neutral tonemap delta expected");
                Assert.True(MaxAbsDelta(baseline, acesOut) > 0.5f, "ACES tonemap delta expected");
                Assert.True(MaxAbsDelta(baseline, customOut) > 0.5f, "Custom tonemap delta expected");
                Assert.True(MaxAbsDelta(baseline, extOut) > 0.5f, "External LUT + ColorLookup coexistence delta expected");

                // Verify HDR preserved above 1.0 by SplitToning, ColorCurves, and Log-HDR LUT before tonemap.
                Assert.True(ReadHalfPixel(splitOut, w, w / 2, h / 2).X > 2.0f);
                Assert.True(ReadHalfPixel(curvesOut, w, w / 2, h / 2).X > 2.0f);
                Assert.True(ReadHalfPixel(lut2DOut, w, w / 2, h / 2).X > 1.0f || ReadHalfPixel(lut2DOut, w, w / 2, h / 2).Z > 1.0f);
                // Verify ACES compresses 5.0 linear cleanly into [0, 1].
                Vec4 acesCenter = ReadHalfPixel(acesOut, w, w / 2, h / 2);
                Assert.InRange(acesCenter.X, 0f, 1.001f);
                Assert.InRange(acesCenter.Y, 0f, 1.001f);
                Assert.InRange(acesCenter.Z, 0f, 1.001f);

                var maskedVignette = NeutralGradingCb() with
                {
                    VignetteParams1 = new Vec4(1f, 1f, 0.75f, 1f),
                    VignetteColor = new Vec4(0f, 0f, 0f, 1f)
                };
                byte[] fVigClassic = RunGrade(maskedVignette with
                {
                    VignetteParams0 = new Vec4(0.5f, 0.5f, 2.4f, 2f),
                    VignetteParams1 = new Vec4(2f, 1f, 1f, 0f)
                });
                byte[] fVigMask = RunGrade(maskedVignette);
                Assert.True(MaxAbsDelta(baseline, fVigClassic) > 0.05f);
                Assert.True(MaxAbsDelta(baseline, fVigMask) > 0.05f);
                Assert.Equal(ReadHalfPixel(baseline, w, 3, 8).X * 0.25f, ReadHalfPixel(fVigMask, w, 3, 8).X, precision: 3);
                Assert.Equal(ReadHalfPixel(baseline, w, 28, 8).X, ReadHalfPixel(fVigMask, w, 28, 8).X, precision: 3);
                foreach (float mode in new[] { 3f, 6f })
                {
                    var beforeTone = NeutralGradingCb(mode) with
                    {
                        CameraColor = new Vec4(2f, 1f, 1f, mode),
                        BloomTintAndIntensity = new Vec4(1f, 1f, 1f, 0.5f),
                        BloomDirtParams = new Vec4(0f, 0f, 1f, 1f),
                        IsolationFlags0 = new Vec4(1f, 0f, 1f, 0f),
                        IsolationFlags2 = new Vec4(0f, 1f, 1f, 1f)
                    };
                    var selected = ReadHalfPixel(RunGrade(beforeTone), w, w / 2, h / 2);
                    Assert.InRange(selected.X, 10.97f, 11.03f);
                    Assert.InRange(selected.Y, 6.77f, 6.83f);
                    Assert.InRange(selected.Z, 3.37f, 3.43f);
                }

                // Grain is evaluated in linear space before the display transfer function.
                var finalPipe = CreateFullscreenPipeline(device, finalLdrDxbc);
                var finalCbBuf = device.CreateBuffer<FinalLdrCb>([default], PreviewBufferKind.Constant, mutable: true);
                byte[] RunFinal(FinalLdrCb cb)
                {
                    device.UpdateBuffer<FinalLdrCb>(finalCbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, finalPipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, finalCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, hdrSrc);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, grainTex);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, wrapSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"FinalLdr/{backend.Kind}");
                    return px;
                }
                var baseFinal = new FinalLdrCb
                {
                    GrainParams0 = new Vec4(0f, 0.5f, 1f, 0f),
                    GrainParams1 = new Vec4(w, h, 1f, 0f),
                    GrainParams2 = new Vec4(0f, 0f, 0f, 0f),
                    OutputParams = new Vec4(0f, 1f, 8f, 8f)
                };
                byte[] fBase = RunFinal(baseFinal);
                byte[] fGrain = RunFinal(baseFinal with { GrainParams0 = new Vec4(0.8f, 0.2f, 1f, 0f), GrainParams1 = new Vec4(w, h, 3f, 1f) });
                byte[] fGrainCustom = RunFinal(baseFinal with { GrainParams0 = new Vec4(0.8f, 0.2f, 1f, 0f), GrainParams1 = new Vec4(w, h, 3f, 1f), GrainParams2 = new Vec4(0f, 1f, 0f, 0f) });
                byte[] fDither = RunFinal(baseFinal with { GrainParams2 = new Vec4(0f, 0f, 1f, 0f) });

                Assert.True(MaxAbsDelta(fBase, fGrain) > 0.02f);
                Assert.True(MaxAbsDelta(fBase, fGrainCustom) > 0.02f);
                Assert.True(MaxAbsDelta(fBase, fDither) > 0.0001f);

                // SSAO GTAO: flat wall yields ~0 occlusion (ao ~= 1.0), concave corner yields lower ao, sky yields 1.0.
                var ssaoPipe = CreateFullscreenPipeline(device, ssaoDxbc, PreviewTextureFormat.Rg16Float);
                var ssaoCbBuf = device.CreateBuffer<SsaoCb>([default], PreviewBufferKind.Constant, mutable: true);
                var view = Mat4.Identity;
                var proj = Mat4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
                Assert.True(Mat4.Invert(view * proj, out var invVp));
                var flatDepth = CreateImmutable2DR32(device, w, h, (x, _) => x < 2 ? 1f : 0.9f);
                var cornerDepth = CreateImmutable2DR32(device, w, h, (x, _) => x < 2 ? 1f : (0.9f - MathF.Abs(x - w * 0.5f) * 0.004f));
                var flatNormals = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0f, 0f, -1f, 1f));

                float RunAoCenter(GpuTextureHandle depth)
                {
                    var cb = new SsaoCb
                    {
                        InvViewProj = invVp,
                        ScreenSize = new Vec4(w, h, 1f / w, 1f / h),
                        Projection = new Vec4(0.5f * h * proj.M22, 1.5f, 1.0f, 16f),
                        Filter = new Vec4(0f, 0f, 1f, 0f),
                        ModeParams = new Vec4(6f, 1f, 1f, 0f),
                        WeightParams = new Vec4(1f, 1f, 1f, 0f),
                        ViewMatrix = view
                    };
                    device.UpdateBuffer<SsaoCb>(ssaoCbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(aoRt, default, ssaoPipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ssaoCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, depth);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, flatNormals);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, pointSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(aoRt, w, h, PreviewTextureFormat.Rg16Float);
                    Assert.InRange(ReadRg16R(px, w, 0, h / 2), -0.01f, 0.01f); // sky depth = zero occlusion
                    return ReadRg16R(px, w, w / 2, h / 2);
                }

                float aoFlat = RunAoCenter(flatDepth);
                float aoCorner = RunAoCenter(cornerDepth);
                Assert.InRange(aoFlat, -0.01f, 0.05f);
                Assert.True(aoCorner > aoFlat, $"{backend.Kind}: concave corner occlusion ({aoCorner:F3}) must exceed flat wall occlusion ({aoFlat:F3}).");

                // DoF Bokeh, MotionBlur, Panini, and spatial order CA->LD vs LD->CA on live GPU.
                var dofPipe = CreateFullscreenPipeline(device, dofDxbc);
                var dofCbBuf = device.CreateBuffer<DofCb>([default], PreviewBufferKind.Constant, mutable: true);
                device.UpdateBuffer<DofCb>(dofCbBuf, [new DofCb
                {
                    Params0 = new Vec4(2f, 2f, 1f, 8f),
                    Params1 = new Vec4(1f / w, 1f / h, 0.1f, 100f),
                    Params2 = new Vec4(0.5f, 1.5f, 3f, 8f),
                    Params4 = new Vec4(6f, 6f, 0f, 0f),
                    BokehParams = new Vec4(6f, 1f, 0f, 1f)
                }]);
                device.SetRenderPass(new PreviewRenderPassDesc(rt, default, dofPipe, 0, 0, w, h));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, dofCbBuf);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, hdrSrc);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, flatDepth);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, pointSamp);
                device.DrawVertices(3);
                device.ClearBindings();
                var dofPixels = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                AssertAllFinite(dofPixels, $"DoF/{backend.Kind}");
                Assert.True(MaxAbsDelta(baseline, dofPixels) > 0.01f, $"{backend.Kind}: DoF must change the HDR image.");

                var mbPipe = CreateFullscreenPipeline(device, mbDxbc);
                var mbCbBuf = device.CreateBuffer<MotionBlurCb>([default], PreviewBufferKind.Constant, mutable: true);
                var velTex = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0.08f, 0f, 0f, 1f));
                device.UpdateBuffer<MotionBlurCb>(mbCbBuf, [new MotionBlurCb
                {
                    InvViewProj = invVp, PrevViewProj = view * proj,
                    Params0 = new Vec4(1f, 0.1f, 8f, 0.001f),
                    Params1 = new Vec4(1f / w, 1f / h, 0.02f, 0f),
                    Params2 = new Vec4(1f, 0f, 1f, 0f)
                }]);
                device.SetRenderPass(new PreviewRenderPassDesc(rt, default, mbPipe, 0, 0, w, h));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, mbCbBuf);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, hdrSrc);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, flatDepth);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, velTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, pointSamp);
                device.DrawVertices(3);
                device.ClearBindings();
                var motionBlurPixels = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                AssertAllFinite(motionBlurPixels, $"MotionBlur/{backend.Kind}");
                Assert.True(MaxAbsDelta(baseline, motionBlurPixels) > 0.01f, $"{backend.Kind}: MotionBlur must change the HDR image.");

                var paniniPipe = CreateFullscreenPipeline(device, paniniDxbc);
                var paniniCbBuf = device.CreateBuffer<PaniniCb>([new PaniniCb
                {
                    Params0 = new Vec4(0.7f, 1.0f, 0f, 1f / MathF.Tan(MathF.PI / 6f)),
                    Params1 = new Vec4(0.577f, 0.577f, 1f, 1f)
                }], PreviewBufferKind.Constant, mutable: true);
                device.SetRenderPass(new PreviewRenderPassDesc(rt, default, paniniPipe, 0, 0, w, h));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, paniniCbBuf);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, hdrSrc);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                device.DrawVertices(3);
                device.ClearBindings();
                var paniniPixels = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                AssertAllFinite(paniniPixels, $"Panini/{backend.Kind}");
                Assert.True(MaxAbsDelta(baseline, paniniPixels) > 0.01f, $"{backend.Kind}: Panini must change the HDR image.");

                // Spatial execution order test: CA -> LD vs LD -> CA produces distinct GPU output.
                var orderSrc = CreateImmutable2DHalf(device, w, h, (x, y) =>
                {
                    if ((x is >= 4 and <= 8 or >= 23 and <= 27) && y is >= 4 and <= 27)
                        return new Vec4(4.0f, 0.5f, 0.2f, 1f);
                    if ((y is >= 4 and <= 8 or >= 23 and <= 27) && x is >= 4 and <= 27)
                        return new Vec4(0.2f, 3.5f, 4.5f, 1f);
                    return new Vec4(0.1f, 0.1f, 0.1f, 1f);
                });
                var caPipe = CreateFullscreenPipeline(device, caDxbc);
                var ldPipe = CreateFullscreenPipeline(device, ldDxbc);
                var caCbBuf = device.CreateBuffer<CaCb>([new CaCb { CaParams = new Vec4(0.85f, 8f, 1f, 0f) }], PreviewBufferKind.Constant, mutable: true);
                float theta = MathF.Min(160f, 1.6f * 60f) * (MathF.PI / 180f);
                var ldCbBuf = device.CreateBuffer<LensDistortionCb>([new LensDistortionCb
                {
                    LensP1 = new Vec4(0f, 0f, 1f, 1f),
                    LensP2 = new Vec4(1f / theta, 2f * MathF.Tan(theta * 0.5f), 1f, -60f)
                }], PreviewBufferKind.Constant, mutable: true);

                void RunCa(GpuTextureHandle src, GpuTextureHandle dst)
                {
                    device.SetRenderPass(new PreviewRenderPassDesc(dst, default, caPipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, caCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, src);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, specLut);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                }
                void RunLd(GpuTextureHandle src, GpuTextureHandle dst)
                {
                    device.SetRenderPass(new PreviewRenderPassDesc(dst, default, ldPipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ldCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, src);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                }

                RunCa(orderSrc, rtAux);
                var caOnly = device.ReadPixels(rtAux, w, h, PreviewTextureFormat.Rgba16Float);
                RunLd(rtAux, rt);
                byte[] caThenLd = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);

                RunLd(orderSrc, rtAux);
                var ldOnly = device.ReadPixels(rtAux, w, h, PreviewTextureFormat.Rgba16Float);
                RunCa(rtAux, rt);
                byte[] ldThenCa = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);

                Assert.True(MaxAbsDelta(caOnly, caThenLd) > 0.01f);
                Assert.True(MaxAbsDelta(ldOnly, ldThenCa) > 0.01f);
                float caLdDelta = MaxAbsDelta(caThenLd, ldThenCa);
                Assert.True(caLdDelta > 0.05f,
                    $"{backend.Kind}: CA->LD and LD->CA must produce distinct spatial outputs (maxAbsDelta={caLdDelta:F4}).");

                device.UpdateBuffer<CaCb>(caCbBuf, [new CaCb
                {
                    CaParams = new Vec4(0.85f, 3f, 0f, 1f),
                    LensP1 = new Vec4(0f, 0f, 1f, 1f),
                    LensP2 = new Vec4(1f / theta, 2f * MathF.Tan(theta * 0.5f), 1f, -60f)
                }]);
                RunCa(orderSrc, rt);
                var urpCombined = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                Assert.True(MaxAbsDelta(ldOnly, urpCombined) > 0.01f);
                Assert.True(MaxAbsDelta(caOnly, urpCombined) > 0.01f);

                device.DestroyBuffer(ldCbBuf);
                device.DestroyBuffer(caCbBuf);
                device.DestroyGraphicsPipeline(ldPipe);
                device.DestroyGraphicsPipeline(caPipe);
                device.DestroyTexture(orderSrc);
                device.DestroyBuffer(paniniCbBuf);
                device.DestroyGraphicsPipeline(paniniPipe);
                device.DestroyTexture(velTex);
                device.DestroyBuffer(mbCbBuf);
                device.DestroyGraphicsPipeline(mbPipe);
                device.DestroyBuffer(dofCbBuf);
                device.DestroyGraphicsPipeline(dofPipe);
                device.DestroyTexture(flatNormals);
                device.DestroyTexture(cornerDepth);
                device.DestroyTexture(flatDepth);
                device.DestroyBuffer(ssaoCbBuf);
                device.DestroyGraphicsPipeline(ssaoPipe);
                device.DestroyBuffer(finalCbBuf);
                device.DestroyGraphicsPipeline(finalPipe);
                device.DestroyBuffer(gradeCbBuf);
                device.DestroyGraphicsPipeline(gradePipe);
                device.DestroyBuffer(bloomCb);
                device.DestroyGraphicsPipeline(bloomPipe);
                device.DestroyGraphicsPipeline(stopNanPipe);
                device.DestroyTexture(grainTex);
                device.DestroyTexture(maskTex);
                device.DestroyTexture(specLut);
                device.DestroyTexture(extLut3D);
                device.DestroyTexture(extLut2D);
                device.DestroyTexture(lut3D);
                device.DestroyTexture(lut2D);
                device.DestroyTexture(curvesTex);
                device.DestroyTexture(dirtTex);
                device.DestroyTexture(bloomBright);
                device.DestroyTexture(whiteExp);
                device.DestroyTexture(blackTex);
                device.DestroyTexture(nanSrc);
                device.DestroyTexture(hdrSrc);
                device.DestroyTexture(aoRt);
                device.DestroyTexture(rtAux);
                device.DestroyTexture(rt);
                device.DestroySampler(pointSamp);
                device.DestroySampler(wrapSamp);
                device.DestroySampler(linearSamp);
            }
            _output.WriteLine($"Isolated post-FX & HDR preservation verified on {backend.Kind}");
        }
    }

    [Fact]
    public void LateUrpFeatureAndOverlay_KeepTheCameraToneCurveAndCurrentDiagnosticCapture()
    {
        const int size = 64, target = 17;
        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            using var context = device.EnterContextScope();
            renderer.SetCapturePreTonemapHdr(true);
            renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(
                new Vec4(0.4f, 0.1f, 0.05f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f),
                IsDoubleSided: true, IsUnlit: true));
            ShaderPreviewRenderer.Vertex[] vertices =
            [
                new(new(-1f, -1f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.Zero),
                new(new(1f, -1f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.UnitX),
                new(new(0f, 1f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.UnitY)
            ];
            renderer.AddMesh(1, vertices, [0, 1, 2]);
            var camera = new FreeFlyCameraState { Position = new Vec3(0f, 0f, 4f), NearPlane = 0.1f, FarPlane = 30f };
            var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
                Mat4.CreateLookAt(camera.Position, Vec3.Zero, Vec3.UnitY), camera.ComputeProjectionMatrix(1f), camera.Position);
            Scene3DShaderDraw[] draws = [new(target, -1, 1, Mat4.Identity, 4f, IsFallbackPbr: true)];
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                CameraVolumes = new Scene3DCameraVolumeStack(true, new Scene3DCameraGrading(uint.MaxValue, null),
                    [new Scene3DColorVolume(1f, 0f, null, 1f, null, null, Scene3DTonemapping.Aces)]),
                RendererFeatures =
                [
                    new("Highlight", "HighlightPlusRenderPassFeature", "HighlightPlus",
                        Scene3DUrpFeatureKind.HighlightPlus, true, (int)UrpRenderPassEvent.AfterRenderingPostProcessing,
                        0, Scene3DRendererFeatureSupportKind.PartiallySupported, string.Empty)
                ]
            };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, camera.Position);
            var options = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableFog = false, EnableShadows = false, EnableSkybox = false, CaptureHdrPixels = true
            };
            Scene3DShaderFrame Render(Scene3DShaderDraw[] geometry, Scene3DShaderRenderOptions config) =>
                renderer.Render(geometry, view, projection, eye, size, size, 0f,
                    System.Threading.CancellationToken.None, config, lighting, camera.NearPlane, camera.FarPlane);
            var scene = Render(draws, options);
            var hdr = Assert.IsType<Half[]>(renderer.CapturePreTonemapHdrCopy(size, size));
            var highlighted = Render(draws, options with
            {
                Highlights = new Dictionary<int, Scene3DHighlightEffectInfo>
                {
                    [target] = new() { Overlay = 1f, OverlayColor = new Vec4(0f, 0f, 1f, 1f) }
                }
            });
            Assert.Equal(hdr, renderer.CapturePreTonemapHdrCopy(size, size));
            Assert.Equal(scene.HdrRgbaPixels, highlighted.HdrRgbaPixels);
            Assert.False(scene.RgbaPixels.AsSpan().SequenceEqual(highlighted.RgbaPixels));

            Render([], options with { RequireCpuReadback = false });
            Assert.False(hdr.AsSpan().SequenceEqual(renderer.CapturePreTonemapHdrCopy(size, size)));
            Render(draws, options with { DiagnosticMode = Scene3DDiagnosticBufferMode.Depth });
            Assert.Equal(hdr, renderer.CapturePreTonemapHdrCopy(size, size));

            var intermediate = Render(draws, options with { RequireCpuReadback = false, HasFollowingOverlay = true });
            Assert.Empty(intermediate.RgbaPixels);
            var composed = Render([], options with
            {
                SkipPostProcessing = true, IsOverlayPass = true, PreserveColorTarget = true, OverlayClearDepth = true
            });
            int center = (size / 2 * size + size / 2) * 4;
            for (int channel = center; channel < center + 3; channel++)
                Assert.InRange(Math.Abs(scene.RgbaPixels[channel] - composed.RgbaPixels[channel]), 0, 1);
        }
    }

    [Fact]
    public void MotionBlur_DropsHistoryOnExplicitCutsAndTeleports_AndResumesOnTheNextFrame()
    {
        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, Vec3.Zero);
            var options = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableFog = false, EnableShadows = false, EnableSkybox = false
            };
            renderer.SetAdvancedPostFxState(EvaluatedAdvancedPostFxState.Disabled with
            {
                MotionBlur = new EvaluatedAdvancedMotionBlur(Intensity: 1f, Clamp: 0.08f, MinimumVelocity: 0.001f, Quality: 2)
            });
            bool Draw(float x, float time)
            {
                var eye = new Vec3(x, 0f, 4f);
                var view = Mat4.CreateLookAt(eye, new Vec3(x, 0f, 0f), Vec3.UnitY);
                var projection = Mat4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 30f);
                renderer.Render([], view, projection, eye, 32, 32, time, System.Threading.CancellationToken.None,
                    options, lighting, 0.1f, 30f);
                return renderer.GetDiagnosticPostFxBufferTexture(
                    D3D11ShaderPreviewRenderer.SceneRenderer.Scene3DPostFxDiagnosticBuffer.MotionBlur).IsValid;
            }

            Assert.False(Draw(0f, 0f));
            Assert.True(Draw(0.2f, 0.01f));
            renderer.NotifyCameraCut();
            Assert.False(Draw(0.5f, 0.02f));
            Assert.True(Draw(0.7f, 0.03f));
            Assert.False(Draw(500f, 0.04f));
        }
    }

    [Fact]
    public void BuildCanonicalExecutionPlan_OrdersStagesCorrectlyAcrossAllPipelinesAndVersions()
    {
        var builtIn = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(RenderPipelineKind.BuiltIn, 2021, 3);
        var builtInPpv1 = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(RenderPipelineKind.BuiltIn, 2017, 4, isPostProcessingV1: true);
        var lwrp = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(RenderPipelineKind.Urp, 2018, 4, isLightweightPipeline: true);
        var urp13 = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(RenderPipelineKind.Urp, 2022, 1);
        var urp14 = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(RenderPipelineKind.Urp, 2022, 2);
        var urp6000 = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(RenderPipelineKind.Urp, 6000, 0);
        var hdrp = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(RenderPipelineKind.Hdrp, 14, 0);

        Assert.DoesNotContain(lwrp, static s => s.PassId == SrpPostProcessPassId.StopNaN);
        Assert.DoesNotContain(builtIn, static s => s.PassId is SrpPostProcessPassId.PaniniProjection or SrpPostProcessPassId.PlanarReflections);
        Assert.DoesNotContain(builtInPpv1, static s => s.PassId is SrpPostProcessPassId.PaniniProjection or SrpPostProcessPassId.LensDistortion or SrpPostProcessPassId.PlanarReflections);

        int IndexOf(IReadOnlyList<SrpExecutionStageDescriptor> list, SrpPostProcessPassId id) =>
            list.ToList().FindIndex(s => s.PassId == id);

        Assert.True(IndexOf(builtIn, SrpPostProcessPassId.MotionBlur) < IndexOf(builtIn, SrpPostProcessPassId.DepthOfField));
        Assert.True(IndexOf(builtInPpv1, SrpPostProcessPassId.MotionBlur) < IndexOf(builtInPpv1, SrpPostProcessPassId.DepthOfField));
        Assert.True(IndexOf(lwrp, SrpPostProcessPassId.MotionBlur) < IndexOf(lwrp, SrpPostProcessPassId.DepthOfField));
        Assert.True(IndexOf(urp13, SrpPostProcessPassId.DepthOfField) < IndexOf(urp13, SrpPostProcessPassId.MotionBlur));
        Assert.True(IndexOf(urp14, SrpPostProcessPassId.DepthOfField) < IndexOf(urp14, SrpPostProcessPassId.MotionBlur));
        Assert.True(IndexOf(urp6000, SrpPostProcessPassId.DepthOfField) < IndexOf(urp6000, SrpPostProcessPassId.MotionBlur));
        Assert.True(IndexOf(hdrp, SrpPostProcessPassId.DepthOfField) < IndexOf(hdrp, SrpPostProcessPassId.MotionBlur));
        Assert.True(IndexOf(hdrp, SrpPostProcessPassId.AutoExposure) < IndexOf(hdrp, SrpPostProcessPassId.DepthOfField));
        foreach (var pipeline in new[] { urp13, urp14, urp6000, hdrp })
        {
            Assert.True(IndexOf(pipeline, SrpPostProcessPassId.MotionBlur) < IndexOf(pipeline, SrpPostProcessPassId.PaniniProjection));
            Assert.True(IndexOf(pipeline, SrpPostProcessPassId.PaniniProjection) < IndexOf(pipeline, SrpPostProcessPassId.Bloom));
        }
        Assert.True(IndexOf(builtIn, SrpPostProcessPassId.ChromaticAberration) < IndexOf(builtIn, SrpPostProcessPassId.LensDistortion));
        Assert.True(IndexOf(urp13, SrpPostProcessPassId.LensDistortion) < IndexOf(urp13, SrpPostProcessPassId.ChromaticAberration));
        Assert.True(IndexOf(urp14, SrpPostProcessPassId.LensDistortion) < IndexOf(urp14, SrpPostProcessPassId.ChromaticAberration));
        Assert.True(IndexOf(urp6000, SrpPostProcessPassId.LensDistortion) < IndexOf(urp6000, SrpPostProcessPassId.ChromaticAberration));
        Assert.True(IndexOf(hdrp, SrpPostProcessPassId.LensDistortion) < IndexOf(hdrp, SrpPostProcessPassId.ChromaticAberration));

        foreach (var pipeline in new[] { builtIn, builtInPpv1, lwrp, urp13, urp14, urp6000, hdrp })
        {
            int vignette = IndexOf(pipeline, SrpPostProcessPassId.Vignette);
            Assert.True(vignette >= 0 && pipeline[vignette].IsHdrStage);
            Assert.True(vignette < IndexOf(pipeline, SrpPostProcessPassId.WhiteBalance));
            Assert.True(vignette < IndexOf(pipeline, SrpPostProcessPassId.Tonemapping));
            Assert.True(IndexOf(pipeline, SrpPostProcessPassId.Tonemapping) < IndexOf(pipeline, SrpPostProcessPassId.FilmGrain));
        }

        // Isolation mask Solo produces strictly that single stage.
        var soloBloom = SrpExtendedPostProcessEvaluator.BuildCanonicalExecutionPlan(
            RenderPipelineKind.Hdrp, 14, 0, isolation: PostFxIsolationMask.Solo(PostFxEffectFlags.Bloom));
        var only = Assert.Single(soloBloom);
        Assert.Equal(SrpPostProcessPassId.Bloom, only.PassId);
        Assert.True(only.IsHdrStage);
    }

    [Fact]
    public void VisualCapture_PreTonemapHdrAndComposedFrame_PreserveHdrAndIsolateEffects_AcrossBackends()
    {
        const int w = 160;
        const int h = 90;
        var intenseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.IntenseHdrLighting, w, h);
        var service = new Scene3DVisualCaptureService();

        foreach (var backend in GetRequiredBackends())
        {
            var result = service.CaptureSyntheticScene(intenseScene, new VisualCaptureRequest(
                Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h,
                CaptureHdrPixels: true)
            {
                CapturePreTonemapHdr = true
            });

            Assert.NotNull(result.PreTonemapHdr?.Rgba16);
            Assert.Equal(VisualHdrStage.PreTonemapping, result.PreTonemapHdr!.Stage);

            float maxPreTonemap = 0f;
            Half[] preHdr = result.PreTonemapHdr.Rgba16!;
            for (int i = 0; i < preHdr.Length; i += 4)
            {
                float r = (float)preHdr[i];
                float g = (float)preHdr[i + 1];
                float b = (float)preHdr[i + 2];
                Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b));
                maxPreTonemap = MathF.Max(maxPreTonemap, MathF.Max(r, MathF.Max(g, b)));
            }
            byte[] rgba8 = result.Image.Rgba8;
            double imgSum = 0;
            int imgMax = 0;
            for (int i = 0; i < rgba8.Length; i += 4)
            {
                imgMax = Math.Max(imgMax, Math.Max(rgba8[i], Math.Max(rgba8[i + 1], rgba8[i + 2])));
                imgSum += (0.2126f * rgba8[i] + 0.7152f * rgba8[i + 1] + 0.0722f * rgba8[i + 2]) / 255f;
            }
            float imgMean = (float)(imgSum / Math.Max(1, rgba8.Length / 4));
            Assert.True(maxPreTonemap > 1.0f, $"{backend.Kind}: PreTonemapHdr must preserve HDR > 1.0 (got {maxPreTonemap:F3}); rgba8Mean={imgMean:F4}, rgba8Max={imgMax}.");

            var soloNone = service.CaptureSyntheticScene(intenseScene, new VisualCaptureRequest(
                Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h)
            {
                PostFxIsolationMask = PostFxIsolationMask.None
            });
            var soloTone = service.CaptureSyntheticScene(intenseScene, new VisualCaptureRequest(
                Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h)
            {
                PostFxIsolationMask = PostFxIsolationMask.Solo(PostFxEffectFlags.Tonemapping)
            });

            long delta = 0;
            for (int i = 0; i < soloNone.Image.Rgba8.Length; i += 4)
            {
                delta += Math.Abs(soloTone.Image.Rgba8[i] - soloNone.Image.Rgba8[i])
                       + Math.Abs(soloTone.Image.Rgba8[i + 1] - soloNone.Image.Rgba8[i + 1])
                       + Math.Abs(soloTone.Image.Rgba8[i + 2] - soloNone.Image.Rgba8[i + 2]);
            }
            Assert.True(delta > 0, $"{backend.Kind}: solo Tonemapping must alter frame relative to isolation None.");
            _output.WriteLine($"{backend.Kind}: maxPreTonemap={maxPreTonemap:F2}, soloTonemapDelta={delta}");
        }
    }

    [Fact]
    public void AllPipelineAndPostFxDxbcShaders_TranslateToValidSpirVAndGlsl_AndPassRealSpirVVal()
    {
        string[] targetShaders =
        [
            "SceneSsr.dxbc",
            "ScenePlanarComposite.dxbc",
            "SceneRefraction.dxbc",
            "SceneVolumetricFogInject.dxbc",
            "SceneVolumetricFogApply.dxbc",
            "SceneVolumetricFogRaymarch.dxbc",
            "PostFxStopNaN.dxbc",
            "PostFxDof.dxbc",
            "PostFxMotionBlur.dxbc",
            "PostFxPanini.dxbc",
            "PostFxLensDistortion.dxbc",
            "PostFxChromaticAberration.dxbc",
            "PostFxColorGradingTonemap.dxbc",
            "PostFxFinalLdr.dxbc",
            "HdrpBloomFilter.dxbc",
            "HdrpExposure.dxbc",
            "HdrpSsao.dxbc",
            "HdrpSsaoBlur.dxbc",
            "HdrpLitSsr.dxbc",
            "HdrpSsrDepth.dxbc",
            "HdrpVolumetricFog.dxbc",
            "HdrpProbeFilter.dxbc",
            "HdrpDeferredSceneLighting.dxbc",
            "HdrpLit.dxbc",
            "HdrpLitAdvanced.dxbc",
            "HdrpLitAdvancedApv.dxbc",
            "HdrpLitAdvancedScreen.dxbc",
            "HdrpLitAdvancedScreenApv.dxbc",
            "HdrpLitApv.dxbc",
            "HdrpLitLayered.dxbc",
            "HdrpLitLayeredApv.dxbc",
            "HdrpLitLayeredScreen.dxbc",
            "HdrpLitLayeredScreenApv.dxbc",
            "HdrpLitProbeBlend.dxbc",
            "HdrpLitScreen.dxbc",
            "HdrpLitScreenApv.dxbc",
            "HdrpLitSubsurface.dxbc",
            "HdrpLitSubsurfaceApv.dxbc",
            "HdrpLitSubsurfaceScreen.dxbc",
            "HdrpLitSubsurfaceScreenApv.dxbc"
        ];

        var profile = VulkanShaderTargetProfile.DefaultVulkan11;
        var limits = new VulkanApi.VkPhysicalDeviceLimits
        {
            MaxPerStageDescriptorSampledImages = 1_000_000u,
            MaxPerStageDescriptorSamplers = 1_000_000u,
            MaxPerStageResources = 1_000_000u
        };
        var caps = new PreviewDeviceCapabilities(
            SupportsCompute: true, SupportsAppendBuffer: true, SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true, SupportsS3tc: true, SupportsRgtc: true, SupportsBptc: true,
            MaxMsaaSamples: 8, IsSoftwareRenderer: false, SupportsNativeSpirV: true, SupportsSeparateSamplers: true,
            MaxBindlessTextures: 16384, SupportsPartiallyBoundDescriptors: true, SupportsUpdateAfterBindDescriptors: true,
            SupportsVariableDescriptorCount: true);
        var reflector = new VulkanSpirVReflector(SpirVConstants.Version15, limits, updateAfterBind: true, caps);

        foreach (string name in targetShaders)
        {
            byte[] dxbc = ReadEmbeddedDxbc(name);
            var prog = DxbcParser.Parse(dxbc);

            byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, profile);
            uint execModel = prog.Stage switch
            {
                DxbcShaderStage.Vertex => SpirVExecutionModel.Vertex,
                DxbcShaderStage.Pixel => SpirVExecutionModel.Fragment,
                DxbcShaderStage.Compute => SpirVExecutionModel.GLCompute,
                _ => throw new NotSupportedException($"Unexpected stage {prog.Stage} for {name}.")
            };
            var validation = SpirVBinaryValidator.Validate(
                spv,
                new SpirVValidationOptions(
                    MaxSpirVVersion: profile.MaxSpirVVersion,
                    ExpectedExecutionModel: execModel,
                    ExpectedEntryPoint: "main",
                    RequireStrictStringTermination: true));
            Assert.True(validation.InstructionCount > 0, $"{name}: empty SPIR-V.");

            string targetEnv = validation.Version >= SpirVConstants.Version15 ? "vulkan1.2" : "vulkan1.1";
            bool extOk = SpirVExternalValidator.TryValidateWithSpirVVal(spv, targetEnv, out string? diag, out bool toolAvailable);
            Assert.True(toolAvailable, $"spirv-val must be installed and available to validate {name}.");
            Assert.True(extOk, $"spirv-val ({targetEnv}) failed for {name}: {diag}");

            _ = reflector.ReflectSpirV(spv, (ShaderPreviewProgramKind)prog.Stage, runtimeTextureCount: 1024);

            if (prog.Stage == DxbcShaderStage.Compute)
            {
                var glsl = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(dxbc, GlslTargetProfile.OpenGl45Core));
                Assert.False(string.IsNullOrWhiteSpace(glsl.Compute.GlslSource), $"{name}: empty GLSL compute output.");
            }
            else if (prog.Stage == DxbcShaderStage.Pixel)
            {
                byte[] vs = name.StartsWith("HdrpLit", StringComparison.Ordinal) && name != "HdrpLitSsr.dxbc"
                    ? SceneRendererBuiltinShaders.FallbackPbrVs
                    : SceneRendererBuiltinShaders.FullscreenVs;
                var glsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                    vs, dxbc, GlslTargetProfile.OpenGl45Core));
                Assert.NotNull(glsl.Fragment);
                Assert.False(string.IsNullOrWhiteSpace(glsl.Fragment!.GlslSource), $"{name}: empty GLSL fragment output.");
            }
        }
        _output.WriteLine($"Validated {targetShaders.Length} embedded DXBC shaders via SPIR-V, spirv-val, reflector, and GLSL.");
    }

    [Fact]
    public void HdrpExposureResolve_CurveMappingAndHistogram_AndCpuGpuGradingParity_AcrossBackends()
    {
        byte[] exposureDxbc = ReadEmbeddedDxbc("HdrpExposure.dxbc");
        byte[] gradingDxbc = ReadEmbeddedDxbc("PostFxColorGradingTonemap.dxbc");

        var lggInput = new Scene3DUrpLiftGammaGainState(
            Lift: new Vec4(1.1f, 0.95f, 0.9f, 0.1f),
            Gamma: new Vec4(1.05f, 1.0f, 0.95f, 0.05f),
            Gain: new Vec4(1.15f, 1.0f, 0.9f, 0.08f));
        var smhInput = new Scene3DUrpShadowsMidtonesHighlightsState(
            Shadows: new Vec4(0.9f, 1.0f, 1.15f, 0.1f),
            Midtones: new Vec4(1.05f, 1.0f, 0.95f, -0.05f),
            Highlights: new Vec4(1.2f, 1.05f, 0.85f, 0.12f),
            ShadowsStart: 0.05f,
            ShadowsEnd: 0.35f,
            HighlightsStart: 0.55f,
            HighlightsEnd: 0.95f);

        static float Rec709Luma(Vec3 v) => v.X * 0.2126729f + v.Y * 0.7151522f + v.Z * 0.0721750f;
        static Vec3 PrepareLggLift(Vec4 v)
        {
            var rgb = Vec3.Max(new Vec3(v.X, v.Y, v.Z), Vec3.Zero);
            return ((rgb - new Vec3(Rec709Luma(rgb))) + new Vec3(Math.Clamp(v.W, -1f, 1f))) * 0.15f;
        }
        static Vec3 PrepareLggInvGamma(Vec4 v)
        {
            var rgb = Vec3.Max(new Vec3(v.X, v.Y, v.Z), Vec3.Zero);
            var raw = (rgb - new Vec3(Rec709Luma(rgb))) + new Vec3(Math.Clamp(v.W, -1f, 1f) + 1f);
            return new Vec3(1f / MathF.Max(raw.X, 0.01f), 1f / MathF.Max(raw.Y, 0.01f), 1f / MathF.Max(raw.Z, 0.01f));
        }
        static Vec3 PrepareLggGain(Vec4 v)
        {
            var rgb = Vec3.Max(new Vec3(v.X, v.Y, v.Z), Vec3.Zero);
            return Vec3.Max((rgb - new Vec3(Rec709Luma(rgb))) + new Vec3(Math.Clamp(v.W, -1f, 1f) + 1f), Vec3.Zero);
        }
        static Vec3 PrepareSmh(Vec4 v)
        {
            var rgb = Vec3.Max(new Vec3(v.X, v.Y, v.Z), Vec3.Zero);
            return Vec3.Max((rgb - new Vec3(Rec709Luma(rgb))) + new Vec3(Math.Clamp(v.W, -1f, 1f) + 1f), Vec3.Zero);
        }

        Vec4[] cpuPixels = [new(0.42f, 0.31f, 0.24f, 1f)];
        SrpExtendedPostProcessEvaluator.ApplyColorGradingInPlace(
            cpuPixels,
            new EvaluatedSrpExtendedColorGrading(EvaluatedSrpSplitToning.Default, smhInput, lggInput));
        Vec3 cpuExpected = new(cpuPixels[0].X, cpuPixels[0].Y, cpuPixels[0].Z);

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var linearSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var expPipe = CreateFullscreenPipeline(device, exposureDxbc);
                var expCbBuf = device.CreateBuffer<ExposureResolveCb>([default], PreviewBufferKind.Constant, mutable: true);
                var expRt = device.CreateTexture(new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                // 8x8 reduction input encoding average EV = 2.0 across 64 cells.
                var avgInput = CreateImmutable2DHalf(device, 8, 8, (_, _) => new Vec4(2f, 1f, 0f, 0f));
                // 8x4 histogram input concentrating mass in bin 64 (~0.5 across [-4, 4] -> EV ~= 0).
                var histInput = CreateImmutable2DHalf(device, 8, 4, (x, y) => (y * 8 + x) == 16 ? new Vec4(10f, 0f, 0f, 0f) : Vec4.Zero);
                var prevTex = CreateImmutable2DHalf(device, 1, 1, (_, _) => new Vec4(1f, 1f, 1f, 3f));
                var curvesTex = CreateImmutable2DHalf(device, 2, 3, (x, y) => y switch
                {
                    0 => x == 0 ? new Vec4(-4f, -1f, 0f, 0f) : new Vec4(4f, 5f, 0f, 0f),
                    1 => x == 0 ? new Vec4(-4f, -6f, 0f, 0f) : new Vec4(4f, -6f, 0f, 0f),
                    _ => x == 0 ? new Vec4(-4f, 6f, 0f, 0f) : new Vec4(4f, 6f, 0f, 0f)
                });

                Vec4 RunResolve(GpuTextureHandle inputTex, ExposureResolveCb cb)
                {
                    device.UpdateBuffer<ExposureResolveCb>(expCbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(expRt, default, expPipe, 0, 0, 1, 1));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, expCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, inputTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, prevTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, prevTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, curvesTex);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(expRt, 1, 1, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"HdrpExposure/{backend.Kind}");
                    return ReadHalfPixel(px, 1, 0, 0);
                }

                // CurveMapping maps EV=2.0 along (-4,-1)->(4,5) to EV=3.5.
                Vec4 curveRes = RunResolve(avgInput, new ExposureResolveCb
                {
                    Limits = new Vec4(0f, -6f, 6f, 0f),
                    Meter = new Vec4(12.5f, 1.2f, 0.4f, 0.9f),
                    Adaptation = new Vec4(1f, 0f, 3f, 1f),
                    CurveParams = new Vec4(2f, 2f, 2f, 1f),
                    ExtraResolve = Vec4.Zero
                });
                Assert.InRange(curveRes.W, 3.3f, 3.7f);

                // Histogram centered around previous EV=3.0 shifts output relative to uncentered [-4, 4].
                Vec4 histUncentered = RunResolve(histInput, new ExposureResolveCb
                {
                    Limits = new Vec4(1f, -4f, 4f, 0f),
                    Meter = new Vec4(12.5f, 1.2f, 0.1f, 0.9f),
                    Adaptation = new Vec4(1f, 0f, 3f, 1f),
                    CurveParams = new Vec4(2f, 2f, 2f, 0f),
                    ExtraResolve = Vec4.Zero
                });
                Vec4 histCenteredAndCurve = RunResolve(histInput, new ExposureResolveCb
                {
                    Limits = new Vec4(1f, -4f, 4f, 0f),
                    Meter = new Vec4(12.5f, 1.2f, 0.1f, 0.9f),
                    Adaptation = new Vec4(1f, 0f, 3f, 1f),
                    CurveParams = new Vec4(2f, 2f, 2f, 0f),
                    ExtraResolve = new Vec4(1f, 1f, 0f, 0f)
                });
                Assert.True(histCenteredAndCurve.W > histUncentered.W + 1.0f,
                    $"{backend.Kind}: centered+curve histogram EV ({histCenteredAndCurve.W:F3}) must exceed uncentered ({histUncentered.W:F3}).");

                // Verify LiftGammaGain + SMH CPU-vs-GPU numerical parity.
                var gradePipe = CreateFullscreenPipeline(device, gradingDxbc);
                var gradeCbBuf = device.CreateBuffer<GradingCb>([default], PreviewBufferKind.Constant, mutable: true);
                var gradeRt = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var solidSrc = CreateImmutable2DHalf(device, 4, 4, (_, _) => new Vec4(0.42f, 0.31f, 0.24f, 1f));
                var black4 = CreateImmutable2DHalf(device, 4, 4, (_, _) => Vec4.Zero);
                var neutral1 = CreateImmutable2DHalf(device, 1, 1, (_, _) => Vec4.One);
                var lut3D = CreateLut3D(device, 4, (r, g, b) => new Vec3(r, g, b));

                var parityCb = NeutralGradingCb(mode: 4f) with
                {
                    LggLift = new Vec4(PrepareLggLift(lggInput.Lift), 1f),
                    LggGamma = new Vec4(PrepareLggInvGamma(lggInput.Gamma), 0f),
                    LggGain = new Vec4(PrepareLggGain(lggInput.Gain), 0f),
                    SmhShadows = new Vec4(PrepareSmh(smhInput.Shadows), 1f),
                    SmhMidtones = new Vec4(PrepareSmh(smhInput.Midtones), 0f),
                    SmhHighlights = new Vec4(PrepareSmh(smhInput.Highlights), 0f),
                    SmhRanges = new Vec4(smhInput.ShadowsStart, smhInput.ShadowsEnd, smhInput.HighlightsStart, smhInput.HighlightsEnd),
                    IsolationFlags1 = new Vec4(0f, 1f, 1f, 0f)
                };
                device.UpdateBuffer<GradingCb>(gradeCbBuf, [parityCb]);
                device.SetRenderPass(new PreviewRenderPassDesc(gradeRt, default, gradePipe, 0, 0, 4, 4));
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, gradeCbBuf);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, solidSrc);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, black4);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, neutral1);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, black4);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, black4);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, black4);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, lut3D);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, black4);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 8, lut3D);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, black4);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                device.DrawVertices(3);
                device.ClearBindings();
                byte[] gpuPxBytes = device.ReadPixels(gradeRt, 4, 4, PreviewTextureFormat.Rgba16Float);
                Vec4 gpuOut = ReadHalfPixel(gpuPxBytes, 4, 2, 2);
                Assert.True(Vec3.Distance(new Vec3(gpuOut.X, gpuOut.Y, gpuOut.Z), cpuExpected) < 0.02f,
                    $"{backend.Kind}: LGG+SMH CPU ({cpuExpected}) vs GPU ({gpuOut}) mismatch.");

                device.DestroyTexture(lut3D);
                device.DestroyTexture(neutral1);
                device.DestroyTexture(black4);
                device.DestroyTexture(solidSrc);
                device.DestroyTexture(gradeRt);
                device.DestroyBuffer(gradeCbBuf);
                device.DestroyGraphicsPipeline(gradePipe);
                device.DestroyTexture(curvesTex);
                device.DestroyTexture(prevTex);
                device.DestroyTexture(histInput);
                device.DestroyTexture(avgInput);
                device.DestroyTexture(expRt);
                device.DestroyBuffer(expCbBuf);
                device.DestroyGraphicsPipeline(expPipe);
                device.DestroySampler(linearSamp);
            }
            _output.WriteLine($"HdrpExposure + LGG/SMH CPU/GPU parity verified on {backend.Kind}");
        }
    }

    [Fact]
    public void UrpColorGrading_LogCContrastStageOrderSplitToningAndColorUtils_MatchUnity2022()
    {
        static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        static float Luma709(Vec3 c) => c.X * 0.2126729f + c.Y * 0.7151522f + c.Z * 0.0721750f;
        static float LumaAp1(Vec3 c) => c.X * 0.272229f + c.Y * 0.674082f + c.Z * 0.0536895f;
        static float LogC(float x) => 0.244161f * MathF.Log10(MathF.Max(5.555556f * x + 0.047996f, 1e-6f)) + 0.386036f;
        static float InvLogC(float x) => (MathF.Pow(10f, (x - 0.386036f) / 0.244161f) - 0.047996f) / 5.555556f;
        static float NeutralCurve(float x)
        {
            const float a = 0.2f, b = 0.29f, c = 0.24f, d = 0.272f, e = 0.02f, f = 0.3f;
            return ((x * (a * x + c * b) + d * e) / (x * (a * x + b) + d * f)) - e / f;
        }
        static Vec3 TonemapNeutral(Vec3 x)
        {
            float ws = 1f / NeutralCurve(5.3f);
            return new Vec3(
                Math.Clamp(NeutralCurve(MathF.Max(x.X, 0f) * ws) * ws, 0f, 1f),
                Math.Clamp(NeutralCurve(MathF.Max(x.Y, 0f) * ws) * ws, 0f, 1f),
                Math.Clamp(NeutralCurve(MathF.Max(x.Z, 0f) * ws) * ws, 0f, 1f));
        }
        static float SoftLight(float a, float b) =>
            b >= 0.5f
                ? 2f * a * (1f - b) + MathF.Sqrt(MathF.Max(a, 0f)) * (2f * b - 1f)
                : 2f * a * b + a * a * (1f - 2f * b);
        static Vec3 ApplySplitToningExpected(Vec3 linear, Vec3 shadows, Vec3 highlights, float balance, bool inAcesCg)
        {
            var g = new Vec3(MathF.Pow(MathF.Max(linear.X, 0f), 1f / 2.2f), MathF.Pow(MathF.Max(linear.Y, 0f), 1f / 2.2f), MathF.Pow(MathF.Max(linear.Z, 0f), 1f / 2.2f));
            var gSat = Vec3.Clamp(g, Vec3.Zero, Vec3.One);
            float luma = Math.Clamp((inAcesCg ? LumaAp1(gSat) : Luma709(gSat)) + balance, 0f, 1f);
            var sh = Vec3.Lerp(new Vec3(0.5f), shadows, 1f - luma);
            var hi = Vec3.Lerp(new Vec3(0.5f), highlights, luma);
            g = new Vec3(SoftLight(g.X, sh.X), SoftLight(g.Y, sh.Y), SoftLight(g.Z, sh.Z));
            g = new Vec3(SoftLight(g.X, hi.X), SoftLight(g.Y, hi.Y), SoftLight(g.Z, hi.Z));
            return new Vec3(MathF.Pow(MathF.Max(g.X, 0f), 2.2f), MathF.Pow(MathF.Max(g.Y, 0f), 2.2f), MathF.Pow(MathF.Max(g.Z, 0f), 2.2f));
        }
        static Vec3 Rec709ToAp0(Vec3 x) => new(
            Vec3.Dot(x, new Vec3(0.4397010f, 0.3829780f, 0.1773350f)),
            Vec3.Dot(x, new Vec3(0.0897923f, 0.8134230f, 0.0967616f)),
            Vec3.Dot(x, new Vec3(0.0175440f, 0.1115440f, 0.8707040f)));
        static Vec3 Ap0ToAp1(Vec3 x) => new(
            Vec3.Dot(x, new Vec3(1.4514393161f, -0.2365107469f, -0.2149285693f)),
            Vec3.Dot(x, new Vec3(-0.0765537734f, 1.1762296998f, -0.0996759264f)),
            Vec3.Dot(x, new Vec3(0.0083161484f, -0.0060324498f, 0.9977163014f)));
        static Vec3 Ap1ToRec709(Vec3 x) => new(
            Vec3.Dot(x, new Vec3(1.70505f, -0.62179f, -0.08326f)),
            Vec3.Dot(x, new Vec3(-0.13026f, 1.14080f, -0.01055f)),
            Vec3.Dot(x, new Vec3(-0.02400f, -0.12897f, 1.15297f)));
        static float AcesToCc(float x)
        {
            x = Math.Clamp(x, 0f, 65504f);
            return x < 0.000030517578f
                ? (MathF.Log2(0.000015258789f + x * 0.5f) + 9.72f) / 17.52f
                : (MathF.Log2(x) + 9.72f) / 17.52f;
        }
        static float CcToAces(float x) =>
            x < -0.3013698630f
                ? (MathF.Pow(2f, x * 17.52f - 9.72f) - 0.000015258789f) * 2f
                : MathF.Pow(2f, MathF.Min(x, 1.4679954f) * 17.52f - 9.72f);

        const float acesMidGray = 0.4135884f;

        var lggInput = new Scene3DUrpLiftGammaGainState(
            Lift: new Vec4(1.0f, 0.5f, 0.5f, 0.2f),
            Gamma: new Vec4(1.0f, 1.0f, 1.0f, 0.312f),
            Gain: new Vec4(0.8f, 1.0f, 1.2f, -0.1f));
        D3D11ShaderPreviewRenderer.SceneRenderer.PrepareUrpLiftGammaGain(lggInput, out var lift, out var invGamma, out var gain);
        var expLiftRgb = new Vec3(SrgbToLinear(1f), SrgbToLinear(0.5f), SrgbToLinear(0.5f)) * 0.15f;
        var expLift = expLiftRgb - new Vec3(Luma709(expLiftRgb)) + new Vec3(0.2f);
        var expGammaRgb = new Vec3(1f, 1f, 1f) * 0.8f;
        var expGammaRaw = expGammaRgb - new Vec3(Luma709(expGammaRgb)) + new Vec3(1.312f);
        var expInvGamma = new Vec3(1f / expGammaRaw.X, 1f / expGammaRaw.Y, 1f / expGammaRaw.Z);
        var expGainRgb = new Vec3(SrgbToLinear(0.8f), SrgbToLinear(1f), SrgbToLinear(1.2f)) * 0.8f;
        var expGain = Vec3.Max(expGainRgb - new Vec3(Luma709(expGainRgb)) + new Vec3(0.9f), Vec3.Zero);
        Assert.True(Vec3.Distance(lift, expLift) < 1e-5f, $"Lift mismatch: actual={lift}, expected={expLift}");
        Assert.True(Vec3.Distance(invGamma, expInvGamma) < 1e-5f, $"InvGamma mismatch: actual={invGamma}, expected={expInvGamma}");
        Assert.True(Vec3.Distance(gain, expGain) < 1e-5f, $"Gain mismatch: actual={gain}, expected={expGain}");

        var smhInput = new Scene3DUrpShadowsMidtonesHighlightsState(
            Shadows: new Vec4(0.5f, 1.0f, 1.0f, 0.25f),
            Midtones: new Vec4(0.8f, 0.8f, 0.8f, -0.25f),
            Highlights: new Vec4(1.0f, 1.0f, 1.0f, 0.0f),
            ShadowsStart: 0f, ShadowsEnd: 0.3f, HighlightsStart: 0.55f, HighlightsEnd: 1f);
        D3D11ShaderPreviewRenderer.SceneRenderer.PrepareUrpShadowsMidtonesHighlights(smhInput, out var shOut, out var midOut, out var hiOut, out _);
        var expSh = Vec3.Max(new Vec3(SrgbToLinear(0.5f), 1f, 1f) + new Vec3(1.0f), Vec3.Zero);
        var expMid = Vec3.Max(new Vec3(SrgbToLinear(0.8f)) + new Vec3(-0.25f), Vec3.Zero);
        Assert.True(Vec3.Distance(shOut, expSh) < 1e-5f, $"SMH Shadows mismatch: actual={shOut}, expected={expSh}");
        Assert.True(Vec3.Distance(midOut, expMid) < 1e-5f, $"SMH Midtones mismatch: actual={midOut}, expected={expMid}");
        Assert.True(Vec3.Distance(hiOut, Vec3.One) < 1e-5f, $"SMH Highlights mismatch: actual={hiOut}, expected=1");

        var smhMaxW = new Scene3DUrpShadowsMidtonesHighlightsState(
            Shadows: Vec4.One,
            Midtones: Scene3DUrpShadowsMidtonesHighlightsState.Default.Midtones,
            Highlights: new Vec4(1f, 1f, 1f, 0f),
            ShadowsStart: 0f, ShadowsEnd: 0.3f, HighlightsStart: 0.55f, HighlightsEnd: 1f);
        D3D11ShaderPreviewRenderer.SceneRenderer.PrepareUrpShadowsMidtonesHighlights(smhMaxW, out var shMax, out var midDefault, out var hiZeroW, out _);
        Assert.True(Vec3.Distance(shMax, new Vec3(5f)) < 1e-5f, $"SMH (1,1,1,1) must map to (5,5,5), got {shMax}.");
        Assert.True(Vec3.Distance(midDefault, Vec3.One) < 1e-5f, $"SMH Default midtones must map to (1,1,1), got {midDefault}.");
        Assert.True(Vec3.Distance(hiZeroW, Vec3.One) < 1e-5f, $"SMH (1,1,1,0) must map to (1,1,1), got {hiZeroW}.");

        byte[] gradingDxbc = ReadEmbeddedDxbc("PostFxColorGradingTonemap.dxbc");
        Vec4[] samples =
        [
            new(0.05f, 0.05f, 0.05f, 1f),
            new(0.08f, 0.08f, 0.08f, 1f),
            new(0.12f, 0.12f, 0.12f, 1f),
            new(0.08f, 0.04f, 0.02f, 1f),
            new(3.5f, 2.0f, 0.8f, 1f)
        ];

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var linearSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var gradePipe = CreateFullscreenPipeline(device, gradingDxbc);
                var gradeCbBuf = device.CreateBuffer<GradingCb>([default], PreviewBufferKind.Constant, mutable: true);
                var rt = device.CreateTexture(new PreviewTextureDesc(samples.Length, 1, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var srcTex = CreateImmutable2DHalf(device, samples.Length, 1, (x, _) => samples[x]);
                var blackTex = CreateImmutable2DHalf(device, 4, 4, (_, _) => Vec4.Zero);
                var neutral1 = CreateImmutable2DHalf(device, 1, 1, (_, _) => Vec4.One);
                var lut3D = CreateLut3D(device, 4, (r, g, b) => new Vec3(r, g, b));

                Vec4[] RunPixels(GradingCb cb)
                {
                    device.UpdateBuffer<GradingCb>(gradeCbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, gradePipe, 0, 0, samples.Length, 1));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, gradeCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, blackTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, neutral1);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, blackTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, blackTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, blackTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, lut3D);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, blackTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 8, lut3D);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, blackTex);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, samples.Length, 1, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"UnityParity/{backend.Kind}");
                    var outArr = new Vec4[samples.Length];
                    for (int i = 0; i < samples.Length; i++) outArr[i] = ReadHalfPixel(px, samples.Length, i, 0);
                    return outArr;
                }

                // LDR Neutral + Contrast +30 + Saturation +10 + LGG Gamma.w +0.312 matches Unity LogC grading.
                var ldrCb = NeutralGradingCb(mode: 2f) with
                {
                    CameraColor = new Vec4(1f, 1.30f, 1.10f, 2f),
                    LggLift = new Vec4(0f, 0f, 0f, 1f),
                    LggGamma = new Vec4(1f / 1.312f, 1f / 1.312f, 1f / 1.312f, 0f),
                    LggGain = new Vec4(1f, 1f, 1f, 0f),
                    IsolationFlags0 = new Vec4(0f, 0f, 1f, 0f),
                    IsolationFlags1 = new Vec4(0f, 1f, 0f, 0f),
                    IsolationFlags2 = new Vec4(0f, 1f, 1f, 0f)
                };
                var ldrOut = RunPixels(ldrCb);
                for (int i = 0; i < 4; i++)
                {
                    var s = new Vec3(samples[i].X, samples[i].Y, samples[i].Z);
                    var c = TonemapNeutral(s);
                    c = new Vec3(
                        MathF.Max(InvLogC((LogC(c.X) - acesMidGray) * 1.30f + acesMidGray), 0f),
                        MathF.Max(InvLogC((LogC(c.Y) - acesMidGray) * 1.30f + acesMidGray), 0f),
                        MathF.Max(InvLogC((LogC(c.Z) - acesMidGray) * 1.30f + acesMidGray), 0f));
                    c = new Vec3(MathF.Pow(c.X, 1f / 1.312f), MathF.Pow(c.Y, 1f / 1.312f), MathF.Pow(c.Z, 1f / 1.312f));
                    float lum = Luma709(c);
                    var exp = Vec3.Max(new Vec3(lum) + (c - new Vec3(lum)) * 1.10f, Vec3.Zero);
                    var act = new Vec3(ldrOut[i].X, ldrOut[i].Y, ldrOut[i].Z);
                    Assert.True(act.X > 0.05f, $"{backend.Kind}: LDR dark pixel {i} ({s}) was crushed to {act}.");
                    Assert.True(Vec3.Distance(act, exp) < 2e-3f, $"{backend.Kind}: LDR pixel {i} mismatch actual={act}, expected={exp}.");
                }

                // SplitToning neutral gray (0.5) is identity on dark and HDR values; colored matches gamma-2.2 double-SoftLight.
                var splitNeutralOut = RunPixels(NeutralGradingCb(mode: 4f) with
                {
                    SplitToningShadows = new Vec4(0.5f, 0.5f, 0.5f, 0f),
                    SplitToningHighlights = new Vec4(0.5f, 0.5f, 0.5f, 1f),
                    IsolationFlags1 = new Vec4(1f, 0f, 0f, 0f)
                });
                for (int i = 0; i < samples.Length; i++)
                {
                    var act = new Vec3(splitNeutralOut[i].X, splitNeutralOut[i].Y, splitNeutralOut[i].Z);
                    var exp = new Vec3(samples[i].X, samples[i].Y, samples[i].Z);
                    Assert.True(Vec3.Distance(act, exp) < 1e-2f, $"{backend.Kind}: neutral SplitToning mismatch at {i}: actual={act}, expected={exp}.");
                }

                var stSh = new Vec3(0.25f, 0.45f, 0.85f);
                var stHi = new Vec3(0.95f, 0.65f, 0.25f);
                var splitColorOut = RunPixels(NeutralGradingCb(mode: 4f) with
                {
                    SplitToningShadows = new Vec4(stSh, -0.15f),
                    SplitToningHighlights = new Vec4(stHi, 1f),
                    IsolationFlags1 = new Vec4(1f, 0f, 0f, 0f)
                });
                for (int i = 0; i < samples.Length; i++)
                {
                    var act = new Vec3(splitColorOut[i].X, splitColorOut[i].Y, splitColorOut[i].Z);
                    var exp = ApplySplitToningExpected(new Vec3(samples[i].X, samples[i].Y, samples[i].Z), stSh, stHi, -0.15f, inAcesCg: false);
                    Assert.True(Vec3.Distance(act, exp) < 1e-2f, $"{backend.Kind}: SplitToning mismatch at {i}: actual={act}, expected={exp}.");
                }

                // HDR ACEScc contrast + pre-tonemap capture converts AP1 back to linear Rec709.
                var acesCcOut = RunPixels(NeutralGradingCb(mode: 6f) with
                {
                    CameraColor = new Vec4(1f, 1.30f, 1f, 6f),
                    IsolationFlags0 = new Vec4(0f, 0f, 1f, 0f),
                    IsolationFlags2 = new Vec4(0f, 1f, 1f, 1f)
                });
                for (int i = 0; i < 4; i++)
                {
                    var ap0 = Rec709ToAp0(new Vec3(samples[i].X, samples[i].Y, samples[i].Z));
                    var ap0Contrasted = new Vec3(
                        CcToAces((AcesToCc(ap0.X) - acesMidGray) * 1.30f + acesMidGray),
                        CcToAces((AcesToCc(ap0.Y) - acesMidGray) * 1.30f + acesMidGray),
                        CcToAces((AcesToCc(ap0.Z) - acesMidGray) * 1.30f + acesMidGray));
                    var ap1 = Vec3.Max(Ap0ToAp1(ap0Contrasted), Vec3.Zero);
                    var exp = Ap1ToRec709(ap1);
                    var act = new Vec3(acesCcOut[i].X, acesCcOut[i].Y, acesCcOut[i].Z);
                    Assert.True(act.X > 0.02f, $"{backend.Kind}: HDR ACEScc dark pixel {i} crushed to {act}.");
                    Assert.True(Vec3.Distance(act, exp) < 2e-3f, $"{backend.Kind}: HDR ACEScc pixel {i} mismatch actual={act}, expected={exp}.");
                }

                device.DestroyTexture(lut3D);
                device.DestroyTexture(neutral1);
                device.DestroyTexture(blackTex);
                device.DestroyTexture(srcTex);
                device.DestroyTexture(rt);
                device.DestroyBuffer(gradeCbBuf);
                device.DestroyGraphicsPipeline(gradePipe);
                device.DestroySampler(linearSamp);
            }

            // Verify SceneRenderer converts ColorFilter from sRGB to linear before multiplying.
            const int size = 32;
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            using var ctx = device.EnterContextScope();
            renderer.SetCapturePreTonemapHdr(true);
            renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(
                new Vec4(0.8f, 0.8f, 0.8f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f),
                IsDoubleSided: true, IsUnlit: true));
            ShaderPreviewRenderer.Vertex[] verts =
            [
                new(new(-2f, -2f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.Zero),
                new(new(2f, -2f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.UnitX),
                new(new(0f, 2f, 0f, 1f), Vec4.UnitZ, Vec4.UnitX, Vec4.One, Vec4.UnitY)
            ];
            renderer.AddMesh(1, verts, [0, 1, 2]);
            var cam = new FreeFlyCameraState { Position = new Vec3(0f, 0f, 3f), NearPlane = 0.1f, FarPlane = 20f };
            var (view, proj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
                Mat4.CreateLookAt(cam.Position, Vec3.Zero, Vec3.UnitY), cam.ComputeProjectionMatrix(1f), cam.Position);
            Scene3DShaderDraw[] draws = [new(1, -1, 1, Mat4.Identity, 3f, IsFallbackPbr: true)];
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableFog = false, EnableShadows = false, EnableSkybox = false };

            Vec3 RenderFilterCenter(Vec3 colorFilterSrgb)
            {
                var env = new Scene3DEnvironmentInfo
                {
                    ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
                    CameraVolumes = new Scene3DCameraVolumeStack(true, new Scene3DCameraGrading(uint.MaxValue, null),
                        [new Scene3DColorVolume(1f, 0f, null, 0f, 0f, 0f, Scene3DTonemapping.None) { ColorFilter = colorFilterSrgb }])
                };
                var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, cam.Position);
                renderer.Render(draws, view, proj, eye, size, size, 0f, System.Threading.CancellationToken.None, opts, lighting, cam.NearPlane, cam.FarPlane);
                var pre = Assert.IsType<Half[]>(renderer.CapturePreTonemapHdrCopy(size, size));
                int idx = (size / 2 * size + size / 2) * 4;
                return new Vec3((float)pre[idx], (float)pre[idx + 1], (float)pre[idx + 2]);
            }

            var basePx = RenderFilterCenter(Vec3.One);
            var filterSrgb = new Vec3(0.5f, 0.25f, 0.8f);
            var filteredPx = RenderFilterCenter(filterSrgb);
            var ratio = new Vec3(filteredPx.X / basePx.X, filteredPx.Y / basePx.Y, filteredPx.Z / basePx.Z);
            var expRatio = new Vec3(SrgbToLinear(filterSrgb.X), SrgbToLinear(filterSrgb.Y), SrgbToLinear(filterSrgb.Z));
            Assert.True(Vec3.Distance(ratio, expRatio) < 1e-2f,
                $"{backend.Kind}: ColorFilter sRGB->Linear ratio mismatch actual={ratio}, expected={expRatio} (base={basePx}, filtered={filteredPx}).");
        }
    }
}
